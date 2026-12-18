namespace ClaudeSkydive.Voice;

/// <summary>A microphone giving 16 kHz mono 16-bit samples (each daemon has its own).</summary>
public interface IMicrophone : IDisposable
{
    /// <summary>Start recording; throws when there is no microphone or no permission.</summary>
    void Start(Action<short[]> onAudio);
    void Stop();
    bool Running { get; }
}

public enum CaptionState { Listening, Finishing, Error, Claude }

/// <summary>The small caption that shows the words while you talk.</summary>
public interface ICaption
{
    void Show(string text, CaptionState state);
    void Hide();
}

/// <summary>
/// Hold the key, talk, let go: the words are typed where you are. While held, audio goes to the speech service
/// and the caption shows what it hears; on release the final text is typed (dictations are typed in the order
/// they were spoken). A short tap, or another key pressed with it (a shortcut), sends nothing and types nothing.
/// The microphone opens on the first press and stays open a little while after, so the next start is instant;
/// the moment before each press is kept, so the first word is not cut off.
/// A second key sends what you say to a Claude chat instead. Two taps of it keep listening: each time you pause,
/// what you said is sent, and nothing leaves the machine until you speak again.
/// </summary>
public sealed class Dictation : IDisposable
{
    private readonly ISpeechEngine _engine;
    private readonly IMicrophone _mic;
    private readonly ICaption? _caption;
    private readonly Func<string, Task> _type;
    private readonly Func<string, Task>? _toClaude;
    private readonly Func<string, Task>? _toChat;
    private readonly VoiceOptions _o;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private Utterance? _current;
    private Utterance? _tail; // just released: its last word may still be coming
    private readonly short[] _preRoll = new short[Pcm.Samples(300)];
    private int _preRollFill, _preRollAt;
    private Task _typed = Task.CompletedTask;
    private Timer? _micTimer;
    private long _micGeneration;
    public event Action<string>? Said;
    /// <summary>The text of each dictation as it is typed (tests, the log).</summary>
    public event Action<string>? Typed;

    /// <param name="toClaude">Where "Claude, ..." instructions go (the agents); null = they are typed like anything else.</param>
    /// <param name="toChat">Sends a message to the Claude chat that is open (the Claude key).</param>
    public Dictation(ISpeechEngine engine, IMicrophone mic, ICaption? caption, Func<string, Task> type, VoiceOptions o, Func<DateTime>? now = null,
        Func<string, Task>? toClaude = null, Func<string, Task>? toChat = null)
    {
        _engine = engine; _mic = mic; _caption = o.Caption ? caption : null; _type = type; _o = o; _now = now ?? (() => DateTime.UtcNow);
        _toClaude = o.TalkToClaude ? toClaude : null;
        _toChat = toChat;
    }

    /// <summary>Each instruction as it is given to Claude (tests, the log).</summary>
    public event Action<string>? ToldClaude;

    public bool Active { get { lock (_gate) return _current is not null; } }

    // Listening on for the chat, between the things you say.
    private bool _listening;
    private readonly List<short> _ear = new();
    private double _floor = double.MaxValue, _nextFloor = double.MaxValue;
    private int _floorMs, _loudBlocks, _quietMs;
    private const string ListeningText = "Listening for Claude (tap the key to stop)";

    /// <summary>Two taps of the Claude key turned listening on, and it has not been turned off.</summary>
    public bool Listening { get { lock (_gate) return _listening; } }

    /// <summary>The talk key went down.</summary>
    public void KeyDown() => KeyDown(chat: false);

    /// <summary>A talk key went down.</summary>
    /// <param name="chat">The Claude key: what is said is sent to the chat, not typed.</param>
    public void KeyDown(bool chat)
    {
        if (chat && _toChat is null) return;
        if (Listening) { lock (_gate) _ignoreNextUp = true; StopListening("stopped"); return; }
        Utterance u;
        Utterance? finish = null;
        lock (_gate)
        {
            // Hands-free: a tap while it listens ends it (and the tap's own key-up is not a tap).
            if (_current is { HandsFree: true } free) { finish = free; _current = null; _tail = free; _ignoreNextUp = true; }
        }
        if (finish is not null) { Finish(finish); return; }
        lock (_gate)
        {
            if (_current is not null) return; // key repeat
            _micTimer?.Dispose(); _micTimer = null;
            u = new Utterance(_now()) { Chat = chat };
            // Two taps: listen without holding the key, until the next tap.
            if (_now() - _lastTap < DoubleTap && _lastTapChat == chat) { u.HandsFree = true; _lastTap = DateTime.MinValue; }
            if (u.HandsFree && chat)
            {
                _listening = true;
                _ear.Clear();
                _floor = _nextFloor = double.MaxValue;
                _floorMs = _loudBlocks = _quietMs = 0;
            }
            else
            // The moment before the press: the first syllable often comes with it.
            {
                if (_preRollFill > 0)
                {
                    var start = (_preRollAt - _preRollFill + _preRoll.Length) % _preRoll.Length;
                    for (var i = 0; i < _preRollFill; i++) u.Audio.Add(_preRoll[(start + i) % _preRoll.Length]);
                    _preRollFill = 0;
                }
                _current = u;
            }
        }
        if (!_mic.Running)
        {
            try { _mic.Start(OnAudio); }
            catch (Exception ex)
            {
                lock (_gate) { _current = null; _listening = false; }
                Said?.Invoke($"voice: no microphone: {ex.Message}");
                _caption?.Show($"No microphone: {ex.Message}", CaptionState.Error);
                _ = HideLater();
                return;
            }
        }
        if (u.HandsFree && chat)
        {
            _caption?.Show(ListeningText, CaptionState.Listening);
            Said?.Invoke("voice: listening for Claude: each pause sends, tap the key to stop");
            return;
        }
        _caption?.Show(u.HandsFree ? "Listening, hands-free (tap the key to stop)" : "", CaptionState.Listening);
        u.Started = Task.Run(() => StartSession(u));
        if (u.HandsFree)
        {
            Said?.Invoke("voice: hands-free: tap the key to stop");
            // Never listen for ever: a forgotten hands-free stretch ends by itself.
            _ = Task.Delay(MaxHandsFree, u.Cancel.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                bool mine;
                lock (_gate) { mine = ReferenceEquals(_current, u); if (mine) { _current = null; _tail = u; } }
                if (mine) { Said?.Invoke($"voice: hands-free stopped after {MaxHandsFree.TotalMinutes:0} minutes"); Finish(u); }
            }, TaskScheduler.Default);
        }
    }

    /// <summary>Two presses this close together start hands-free listening.</summary>
    public static readonly TimeSpan DoubleTap = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan MaxHandsFree = TimeSpan.FromMinutes(5);
    private DateTime _lastTap = DateTime.MinValue;
    private bool _lastTapChat;
    private bool _ignoreNextUp;

    private void StopListening(string why)
    {
        Utterance? u;
        lock (_gate)
        {
            if (!_listening) return;
            _listening = false;
            u = _current; _current = null;
        }
        Said?.Invoke($"voice: listening for Claude {why}");
        _caption?.Hide();
        if (u is not null) Finish(u); // said just before: still sent
        CloseMicLater();
    }

    /// <summary>Audio while listening on: a stretch starts with your voice and ends at a pause. True when it is dealt with.</summary>
    private bool Hear(short[] samples)
    {
        Utterance? begun = null, ended = null;
        var late = false;
        lock (_gate)
        {
            if (!_listening) return false;
            var ms = samples.Length * 1000 / Pcm.Rate;
            var loud = Pcm.Rms(samples);
            // The room's own noise is the quietest of the last few seconds; a voice is well above it.
            _nextFloor = Math.Min(_nextFloor, loud);
            if ((_floorMs += ms) >= 3000) { _floor = _nextFloor; _nextFloor = double.MaxValue; _floorMs = 0; }
            var floor = Math.Min(_floor, _nextFloor);
            var voice = loud > Math.Max(SilenceRms, Math.Min(floor, 2000) * 2.5);
            _quietMs = voice ? 0 : _quietMs + ms;
            if (_current is { } u)
            {
                u.HeardMs += ms;
                if (_quietMs < _o.PauseMs && u.HeardMs < 60_000) return false; // goes on: the ordinary way
                lock (u.Audio) u.Audio.AddRange(samples);
                ended = u;
                _current = null;
                _ear.Clear();
                _loudBlocks = 0;
            }
            else
            {
                _ear.AddRange(samples);
                var keep = Pcm.Samples(600);
                if (_ear.Count > keep) _ear.RemoveRange(0, _ear.Count - keep);
                _loudBlocks = voice ? _loudBlocks + 1 : 0;
                if (_loudBlocks >= 2) // one loud block is a knock
                {
                    begun = new Utterance(_now()) { Chat = true, HandsFree = true, OnAndOn = true };
                    begun.Audio.AddRange(_ear);
                    _ear.Clear();
                    _current = begun;
                }
                else late = _quietMs >= _o.ListenMinutes * 60_000;
            }
        }
        if (begun is not null) begun.Started = Task.Run(() => StartSession(begun));
        if (ended is not null) Finish(ended);
        if (late) StopListening($"stopped after {_o.ListenMinutes} quiet minutes");
        return true;
    }

    /// <summary>Nothing to show any more: gone, or back to saying that it is listening.</summary>
    private void Rest()
    {
        if (Listening) _caption?.Show(ListeningText, CaptionState.Listening); else _caption?.Hide();
    }

    private async Task StartSession(Utterance u)
    {
        try
        {
            var s = await _engine.StartAsync(u.Cancel.Token).ConfigureAwait(false);
            s.Partial += raw => { var text = Spoken.Fix(raw, _o.Replace); u.LastText = text; if (!u.Done) _caption?.Show(text, u.Released ? CaptionState.Finishing : CaptionState.Listening); };
            short[] waiting;
            lock (u.Audio) { waiting = u.Audio.ToArray(); u.Session = s; }
            if (waiting.Length > 0) s.Push(waiting);
        }
        catch (SpeechException ex) { u.Error = ex.Message; }
        catch (OperationCanceledException) { }
    }

    /// <summary>Microphone samples (any thread).</summary>
    public void OnAudio(short[] samples)
    {
        if (Hear(samples)) return;
        Utterance? u;
        lock (_gate)
        {
            u = _current ?? _tail;
            if (u is null)
            {
                foreach (var v in samples)
                {
                    _preRoll[_preRollAt] = v;
                    _preRollAt = (_preRollAt + 1) % _preRoll.Length;
                    _preRollFill = Math.Min(_preRoll.Length, _preRollFill + 1);
                }
                return;
            }
        }
        ISpeechSession? s;
        lock (u.Audio)
        {
            u.Audio.AddRange(samples);
            s = u.Session;
        }
        s?.Push(samples);
    }

    /// <summary>Another key went down while the talk key was held: a shortcut, not dictation.</summary>
    public void Cancel()
    {
        Utterance? u;
        lock (_gate) { u = _current; _current = null; }
        if (u is null) return;
        u.Done = true;
        u.Cancel.Cancel();
        _ = DisposeLater(u);
        _caption?.Hide();
        CloseMicLater();
    }

    /// <summary>The talk key came up: settle the text and type it.</summary>
    public void KeyUp()
    {
        Utterance? u;
        lock (_gate)
        {
            if (_ignoreNextUp) { _ignoreNextUp = false; return; }
            if (_current is { HandsFree: true }) return; // hands-free: keep listening
            u = _current; _current = null; _tail = u;
        }
        if (u is null) return;
        if (_now() - u.Down < TimeSpan.FromMilliseconds(_o.MinHoldMs))
        {
            lock (_gate) { _lastTap = _now(); _lastTapChat = u.Chat; _tail = null; }
            u.Done = true;
            u.Cancel.Cancel();
            _ = DisposeLater(u);
            _caption?.Hide();
            CloseMicLater();
            return;
        }
        Finish(u);
    }

    /// <summary>The talking is over: settle the text and type it (or give it to Claude).</summary>
    private void Finish(Utterance u)
    {
        u.Released = true;
        var text = Task.Run(() => Settle(u));
        var before = _typed;
        _typed = Task.Run(async () =>
        {
            Heard h;
            try { h = await text.ConfigureAwait(false); }
            catch (Exception ex) { Said?.Invoke($"voice: {ex.Message}"); h = default; }
            try { await before.ConfigureAwait(false); } catch { }
            try
            {
                if (h.Message is { } m)
                {
                    await _toChat!(m).ConfigureAwait(false);
                    Said?.Invoke($"voice: sent {m.Length} character(s) to Claude ({_engine.Name})");
                    if (!Active) _caption?.Show($"Sent to Claude: {m}", CaptionState.Claude);
                    _ = HideLater();
                    return;
                }
                if (h.Instruction is { } i)
                {
                    await _toClaude!(i).ConfigureAwait(false);
                    ToldClaude?.Invoke(i);
                    return;
                }
                var t = h.Typed ?? "";
                if (t.Length == 0) return;
                await _type(t).ConfigureAwait(false);
                Typed?.Invoke(t);
            }
            catch (Exception ex)
            {
                var what = h.Message is not null ? "Could not send it to Claude" : h.Instruction is null ? "Could not type it" : "Could not give it to Claude";
                Said?.Invoke($"voice: {what.ToLowerInvariant()}: {ex.Message}");
                _caption?.Show($"{what}: {ex.Message}", CaptionState.Error);
                await HideLater().ConfigureAwait(false);
            }
        });
        CloseMicLater();
    }

    /// <summary>What a stretch of talking came to: text to type, or an instruction for Claude.</summary>
    private readonly record struct Heard(string? Typed, string? Instruction, string? Message = null);

    private async Task<Heard> Settle(Utterance u)
    {
        try
        {
            if (!u.OnAndOn) await Task.Delay(Math.Max(0, _o.TailMs)).ConfigureAwait(false); // that one ended in a pause
            lock (_gate) if (ReferenceEquals(_tail, u)) _tail = null;
            await (u.Started ?? Task.CompletedTask).ConfigureAwait(false);
            ISpeechSession? s;
            lock (u.Audio) s = u.Session;
            if (s is null)
            {
                Said?.Invoke($"voice: {u.Error ?? "the speech service could not be reached"}");
                _caption?.Show(u.Error ?? "The speech service could not be reached", CaptionState.Error);
                await HideLater().ConfigureAwait(false);
                return default;
            }
            if (IsSilence(u))
            {
                Said?.Invoke("voice: the microphone heard only silence (is it muted, or is microphone access off for this app?)");
                Rest();
                return default;
            }
            _caption?.Show(u.LastText, CaptionState.Finishing);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var heard = Spoken.Fix(await s.FinishAsync(timeout.Token).ConfigureAwait(false), _o.Replace);
            u.Done = true;
            if (u.Chat)
            {
                var message = Spoken.ToTyped(heard, _o.Commands, trailingSpace: false).Trim();
                if (u.OnAndOn && Spoken.IsStopListening(message)) { StopListening("stopped by voice"); return default; }
                if (message.Any(char.IsLetterOrDigit) && !Spoken.IsFiller(message)) return new Heard(null, null, message);
                Said?.Invoke("voice: nothing to send");
                Rest();
                return default;
            }
            if (_toClaude is not null && Spoken.ForClaude(heard) is { } instruction)
            {
                Said?.Invoke($"voice: to Claude: {instruction}");
                _caption?.Show($"To Claude: {instruction}", CaptionState.Finishing);
                _ = HideLater();
                return new Heard(null, instruction);
            }
            var typed = Spoken.ToTyped(heard, _o.Commands, _o.TrailingSpace);
            Said?.Invoke(typed.Length == 0 ? "voice: nothing to type" : $"voice: typed {typed.Length} character(s) ({_engine.Name})");
            Rest();
            return new Heard(typed, null);
        }
        catch (Exception ex) when (ex is SpeechException or OperationCanceledException)
        {
            u.Done = true;
            var why = ex is OperationCanceledException ? "the speech service took too long" : ex.Message;
            Said?.Invoke($"voice: {why}");
            _caption?.Show(why, CaptionState.Error);
            await HideLater().ConfigureAwait(false);
            return default;
        }
        finally { await DisposeLater(u).ConfigureAwait(false); }
    }

    /// <summary>Nothing louder than a quiet room in the whole stretch: nothing is sent for a final text.</summary>
    private static bool IsSilence(Utterance u)
    {
        short[] a;
        lock (u.Audio) a = u.Audio.ToArray();
        var win = Pcm.Samples(100);
        for (var i = 0; i + win <= a.Length; i += win)
            if (Pcm.Rms(a.AsSpan(i, win)) > SilenceRms) return false;
        return true;
    }

    /// <summary>Speech is well above this; a quiet room is well below.</summary>
    public const double SilenceRms = 250;

    private async Task DisposeLater(Utterance u)
    {
        if (u.Started is { } st) { try { await st.ConfigureAwait(false); } catch { } }
        ISpeechSession? s;
        lock (u.Audio) { s = u.Session; u.Session = null; }
        if (s is not null) { try { await s.DisposeAsync().ConfigureAwait(false); } catch { } }
    }

    private async Task HideLater()
    {
        await Task.Delay(2500).ConfigureAwait(false);
        if (!Active) Rest();
    }

    private void CloseMicLater()
    {
        var gen = Interlocked.Increment(ref _micGeneration);
        lock (_gate)
        {
            _micTimer?.Dispose();
            _micTimer = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_current is not null || _listening || gen != Interlocked.Read(ref _micGeneration)) return;
                    _preRollFill = 0;
                }
                try { _mic.Stop(); } catch { }
            }, null, TimeSpan.FromSeconds(Math.Max(0, _o.KeepMicSeconds)), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Everything typed so far has been typed.</summary>
    public Task Idle => _typed;

    public void Dispose()
    {
        lock (_gate) _listening = false;
        Cancel();
        lock (_gate) { _micTimer?.Dispose(); _micTimer = null; }
        try { _mic.Stop(); } catch { }
        (_engine as IDisposable)?.Dispose();
    }

    private sealed class Utterance
    {
        public Utterance(DateTime down) { Down = down; }
        public DateTime Down { get; }
        public List<short> Audio { get; } = new();
        public ISpeechSession? Session { get; set; }
        public Task? Started { get; set; }
        public string? Error { get; set; }
        public volatile bool Done, Released;
        public bool HandsFree { get; set; }
        /// <summary>For the Claude chat, not for typing.</summary>
        public bool Chat { get; init; }
        /// <summary>One stretch of listening on: begun by a voice, ended by a pause.</summary>
        public bool OnAndOn { get; init; }
        public int HeardMs { get; set; }
        public volatile string LastText = "";
        public CancellationTokenSource Cancel { get; } = new();
    }
}
