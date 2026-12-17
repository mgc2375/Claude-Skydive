namespace ClaudeSkydive.Voice;

/// <summary>A microphone giving 16 kHz mono 16-bit samples (each daemon has its own).</summary>
public interface IMicrophone : IDisposable
{
    /// <summary>Start recording; throws when there is no microphone or no permission.</summary>
    void Start(Action<short[]> onAudio);
    void Stop();
    bool Running { get; }
}

public enum CaptionState { Listening, Finishing, Error }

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
/// </summary>
public sealed class Dictation : IDisposable
{
    private readonly ISpeechEngine _engine;
    private readonly IMicrophone _mic;
    private readonly ICaption? _caption;
    private readonly Func<string, Task> _type;
    private readonly VoiceOptions _o;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private Utterance? _current;
    private readonly short[] _preRoll = new short[Pcm.Samples(300)];
    private int _preRollFill, _preRollAt;
    private Task _typed = Task.CompletedTask;
    private Timer? _micTimer;
    private long _micGeneration;
    public event Action<string>? Said;
    /// <summary>The text of each dictation as it is typed (tests, the log).</summary>
    public event Action<string>? Typed;

    public Dictation(ISpeechEngine engine, IMicrophone mic, ICaption? caption, Func<string, Task> type, VoiceOptions o, Func<DateTime>? now = null)
    {
        _engine = engine; _mic = mic; _caption = o.Caption ? caption : null; _type = type; _o = o; _now = now ?? (() => DateTime.UtcNow);
    }

    public bool Active { get { lock (_gate) return _current is not null; } }

    /// <summary>The talk key went down.</summary>
    public void KeyDown()
    {
        Utterance u;
        lock (_gate)
        {
            if (_current is not null) return; // key repeat
            _micTimer?.Dispose(); _micTimer = null;
            u = new Utterance(_now());
            // The moment before the press: the first syllable often comes with it.
            if (_preRollFill > 0)
            {
                var start = (_preRollAt - _preRollFill + _preRoll.Length) % _preRoll.Length;
                for (var i = 0; i < _preRollFill; i++) u.Audio.Add(_preRoll[(start + i) % _preRoll.Length]);
                _preRollFill = 0;
            }
            _current = u;
        }
        if (!_mic.Running)
        {
            try { _mic.Start(OnAudio); }
            catch (Exception ex)
            {
                lock (_gate) _current = null;
                Said?.Invoke($"voice: no microphone: {ex.Message}");
                _caption?.Show($"No microphone: {ex.Message}", CaptionState.Error);
                _ = HideLater();
                return;
            }
        }
        _caption?.Show("", CaptionState.Listening);
        u.Started = Task.Run(() => StartSession(u));
    }

    private async Task StartSession(Utterance u)
    {
        try
        {
            var s = await _engine.StartAsync(u.Cancel.Token).ConfigureAwait(false);
            s.Partial += text => { u.LastText = text; if (!u.Done) _caption?.Show(text, u.Released ? CaptionState.Finishing : CaptionState.Listening); };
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
        Utterance? u;
        lock (_gate)
        {
            u = _current;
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
        lock (_gate) { u = _current; _current = null; }
        if (u is null) return;
        if (_now() - u.Down < TimeSpan.FromMilliseconds(_o.MinHoldMs))
        {
            u.Done = true;
            u.Cancel.Cancel();
            _ = DisposeLater(u);
            _caption?.Hide();
            CloseMicLater();
            return;
        }
        u.Released = true;
        var text = Task.Run(() => Settle(u));
        var before = _typed;
        _typed = Task.Run(async () =>
        {
            string t;
            try { t = await text.ConfigureAwait(false); }
            catch (Exception ex) { Said?.Invoke($"voice: {ex.Message}"); t = ""; }
            try { await before.ConfigureAwait(false); } catch { }
            if (t.Length == 0) return;
            try
            {
                await _type(t).ConfigureAwait(false);
                Typed?.Invoke(t);
            }
            catch (Exception ex)
            {
                Said?.Invoke($"voice: could not type it: {ex.Message}");
                _caption?.Show($"Could not type it: {ex.Message}", CaptionState.Error);
                await HideLater().ConfigureAwait(false);
            }
        });
        CloseMicLater();
    }

    private async Task<string> Settle(Utterance u)
    {
        try
        {
            await (u.Started ?? Task.CompletedTask).ConfigureAwait(false);
            ISpeechSession? s;
            lock (u.Audio) s = u.Session;
            if (s is null)
            {
                Said?.Invoke($"voice: {u.Error ?? "the speech service could not be reached"}");
                _caption?.Show(u.Error ?? "The speech service could not be reached", CaptionState.Error);
                await HideLater().ConfigureAwait(false);
                return "";
            }
            if (IsSilence(u))
            {
                Said?.Invoke("voice: the microphone heard only silence (is it muted, or is microphone access off for this app?)");
                _caption?.Hide();
                return "";
            }
            _caption?.Show(u.LastText, CaptionState.Finishing);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var heard = await s.FinishAsync(timeout.Token).ConfigureAwait(false);
            u.Done = true;
            var typed = Spoken.ToTyped(heard, _o.Commands, _o.TrailingSpace);
            Said?.Invoke(typed.Length == 0 ? "voice: nothing to type" : $"voice: typed {typed.Length} character(s) ({_engine.Name})");
            _caption?.Hide();
            return typed;
        }
        catch (Exception ex) when (ex is SpeechException or OperationCanceledException)
        {
            u.Done = true;
            var why = ex is OperationCanceledException ? "the speech service took too long" : ex.Message;
            Said?.Invoke($"voice: {why}");
            _caption?.Show(why, CaptionState.Error);
            await HideLater().ConfigureAwait(false);
            return "";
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
    internal const double SilenceRms = 250;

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
        if (!Active) _caption?.Hide();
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
                    if (_current is not null || gen != Interlocked.Read(ref _micGeneration)) return;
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
        public volatile string LastText = "";
        public CancellationTokenSource Cancel { get; } = new();
    }
}
