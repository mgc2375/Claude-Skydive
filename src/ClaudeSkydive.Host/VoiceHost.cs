using System.Text.Json.Nodes;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Host;

/// <summary>Voice dictation in a daemon: the speech engines from voice.json, and typing what was said.</summary>
public static class VoiceHost
{
    /// <summary>The engine voice.json asks for: auto (live, with the uploads fallback), live, or chunks.</summary>
    public static ISpeechEngine Engine(VoiceOptions o, Action<string> say)
    {
        switch (o.Mode.ToLowerInvariant())
        {
            case "live": return new LiveSpeech(o);
            case "chunks": return new ChunkSpeech(o);
            default:
                var auto = new AutoSpeech(new LiveSpeech(o), new ChunkSpeech(o));
                auto.Said += say;
                return auto;
        }
    }

    /// <summary>
    /// Dictation for this machine: talk here, typed here (typer) or on another machine over the paired link (send).
    /// Null with the reason when there is no key.
    /// </summary>
    /// <param name="toClaude">Where "Claude, ..." instructions go; null = typed like the rest.</param>
    /// <param name="toChat">Sends a message to an open Claude chat (the Claude key); null = there is no such key.</param>
    public static Dictation? Create(VoiceOptions o, IMicrophone mic, ICaption? caption, Func<string, Task> type, out string why, Func<string, Task>? toClaude = null, Func<string, Task>? toChat = null)
    {
        if (!o.HasKey) { why = "no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json)"; return null; }
        why = "";
        var d = new Dictation(Engine(o, m => Log.Info($"Voice: {m}")), mic, caption, type, o, toClaude: toClaude, toChat: toChat);
        d.Said += m => Log.Info($"Voice: {m}");
        return d;
    }

    public static string DefaultKey => OperatingSystem.IsMacOS() ? "fn" : "right_ctrl";
}

/// <summary>Types dictated text at the keyboard focus, as you: agents wait while it does, as for your own typing.</summary>
public sealed class VoiceTyper : IDisposable
{
    private readonly Arbiter _arbiter;
    private int? _cursor;
    private readonly SemaphoreSlim _one = new(1, 1);
    public VoiceTyper(Arbiter arbiter) { _arbiter = arbiter; }

    public async Task Type(string text)
    {
        if (text.Length == 0) return;
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            _cursor ??= _arbiter.AcquirePerson("you (voice)", "#FFFFFF").Id;
            _arbiter.NotifyHumanInput(); // a person is at work: agents wait, as for the real keyboard
            await _arbiter.RunAsync(_cursor.Value, new TypeGesture { Text = text }, InputRoute.Real).ConfigureAwait(false);
        }
        finally { _one.Release(); }
    }

    public void Dispose()
    {
        if (_cursor is { } id) { try { _arbiter.Release(id); } catch { } }
    }
}

/// <summary>
/// Spoken instructions to Claude: an event the agents see in their next look (and can wait for), with a sharp
/// close-up of where the mouse was, so "this one" and "here" mean something.
/// </summary>
public sealed class ClaudeEar
{
    private readonly Perception.PerceptionHub _eyes;
    private readonly Func<PointPx?> _pointer;
    public ClaudeEar(Perception.PerceptionHub eyes, Func<PointPx?> pointer) { _eyes = eyes; _pointer = pointer; }

    public Task Hear(string instruction, string? from = null)
    {
        var at = _pointer();
        var where = at is { } p ? $" (their mouse was at ({p.X}, {p.Y}))" : "";
        var regions = at is { } q ? new[] { new RectPx(q.X - 240, q.Y - 160, 480, 320) } : null;
        _eyes.Add(Perception.PerceptionEvent.Said, $"the user said to Claude{(from is null ? "" : $" on {from}")}: \"{instruction}\"{where}", regions);
        Log.Info($"Voice: to Claude: {instruction}");
        return Task.CompletedTask;
    }
}

/// <summary>Dictated text on the paired link (the Mac you talk to, the PC it is typed on).</summary>
public static class VoiceMessages
{
    public static JsonObject Text(string text) => new() { ["t"] = "voice", ["text"] = text };
    public static JsonObject ToClaude(string text) => new() { ["t"] = "voice", ["to"] = "claude", ["text"] = text };
    public static bool IsForClaude(JsonNode m) => m["to"]?.GetValue<string>() == "claude";
    public static bool IsVoice(JsonNode m) => m["t"]?.GetValue<string>() == "voice";
    /// <summary>The text, at most 4000 characters (one dictation; anything longer is not dictation).</summary>
    public static string? TextOf(JsonNode m) => m["text"]?.GetValue<string>() is { Length: > 0 and <= 4000 } t ? t : null;
}

/// <summary>Messages from Claude in the caption (tell_user): shown for a few seconds, never over your own dictation.</summary>
public sealed class CaptionTeller
{
    private readonly ICaption _caption;
    private readonly Func<bool> _dictating;
    private long _shown;
    public CaptionTeller(ICaption caption, Func<bool>? dictating = null) { _caption = caption; _dictating = dictating ?? (() => false); }

    public void Tell(string text, int seconds)
    {
        Log.Info($"Claude says: {text}");
        if (_dictating()) return; // you are talking: the log and the agents' notes still have it
        var mine = Interlocked.Increment(ref _shown);
        _caption.Show(text, CaptionState.Claude);
        _ = Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ =>
        {
            if (Interlocked.Read(ref _shown) == mine && !_dictating()) _caption.Hide();
        }, TaskScheduler.Default);
    }
}

/// <summary>
/// skydived --voice-check: records a few seconds, then tries both ways of reaching NVIDIA with it and says which
/// works on this machine's network, how fast, and what was heard. Nothing is typed.
/// </summary>
public static class VoiceCheck
{
    public static async Task<int> RunAsync(IMicrophone mic, Action<string> say, int seconds = 4)
    {
        VoiceOptions o;
        try { o = VoiceOptions.Load(); }
        catch (Exception ex) { say($"FAIL voice.json: {ex.Message}"); return 2; }
        if (!o.HasKey) { say("FAIL no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json)."); return 2; }
        say($"Recording {seconds} seconds: say a sentence now...");
        var audio = new List<short>();
        try { mic.Start(a => { lock (audio) audio.AddRange(a); }); }
        catch (Exception ex) { say($"FAIL microphone: {ex.Message}"); return 2; }
        await Task.Delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        mic.Stop();
        short[] samples;
        lock (audio) samples = audio.ToArray();
        var loudest = 0.0;
        for (var i = 0; i + Pcm.Samples(100) <= samples.Length; i += Pcm.Samples(100)) loudest = Math.Max(loudest, Pcm.Rms(samples.AsSpan(i, Pcm.Samples(100))));
        say($"{(samples.Length > 0 ? "PASS" : "FAIL")} microphone: {Pcm.Seconds(samples.Length):0.0} s recorded, loudest {loudest:0} (speech is usually 1000+, silence under {Dictation.SilenceRms:0}).");
        if (samples.Length == 0) return 2;
        if (loudest < Dictation.SilenceRms) say("WARN only silence was heard: is the microphone muted, or not allowed for this app?");

        var live = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var e = new LiveSpeech(o))
        {
            try
            {
                await using var s = await e.StartAsync(default).ConfigureAwait(false);
                var started = sw.ElapsedMilliseconds;
                for (var i = 0; i < samples.Length; i += Pcm.Samples(100)) s.Push(samples.AsSpan(i, Math.Min(Pcm.Samples(100), samples.Length - i)));
                sw.Restart();
                var text = Spoken.Fix(await s.FinishAsync(default).ConfigureAwait(false), o.Replace);
                say($"PASS live (nemotron-asr-streaming): connected in {started} ms, text {sw.ElapsedMilliseconds} ms after the audio: \"{text}\"");
                live = true;
            }
            catch (SpeechException ex) { say($"FAIL live: {ex.Message}"); }
        }
        var uploads = false;
        sw.Restart();
        using (var e = new ChunkSpeech(o))
        {
            try
            {
                var text = Spoken.Fix(await e.TranscribeAsync(samples, default).ConfigureAwait(false), o.Replace);
                say($"PASS uploads (parakeet-ctc-1.1b): {sw.ElapsedMilliseconds} ms: \"{text}\"");
                uploads = true;
            }
            catch (SpeechException ex) { say($"FAIL uploads: {ex.Message}"); }
        }
        say(live ? "Voice will hear you live here (words as you say them)."
            : uploads ? "Voice will use the uploads here (words about half a second behind): this network does not carry the live connection."
            : "Voice cannot reach NVIDIA from here: check the key and that grpc.nvcf.nvidia.com can be reached.");
        return live || uploads ? 0 : 1;
    }
}
