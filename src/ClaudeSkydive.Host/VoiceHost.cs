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
    public static Dictation? Create(VoiceOptions o, IMicrophone mic, ICaption? caption, Func<string, Task> type, out string why)
    {
        if (!o.HasKey) { why = "no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json)"; return null; }
        why = "";
        var d = new Dictation(Engine(o, m => Log.Info($"Voice: {m}")), mic, caption, type, o);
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

/// <summary>Dictated text on the paired link (the Mac you talk to, the PC it is typed on).</summary>
public static class VoiceMessages
{
    public static JsonObject Text(string text) => new() { ["t"] = "voice", ["text"] = text };
    public static bool IsVoice(JsonNode m) => m["t"]?.GetValue<string>() == "voice";
    /// <summary>The text, at most 4000 characters (one dictation; anything longer is not dictation).</summary>
    public static string? TextOf(JsonNode m) => m["text"]?.GetValue<string>() is { Length: > 0 and <= 4000 } t ? t : null;
}
