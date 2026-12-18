using System.Runtime.InteropServices;
using ClaudeSkydive.Mac.Native;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Mac;

/// <summary>The Mac's microphone (AVAudioEngine in libskydive, converted there to 16 kHz mono).</summary>
internal sealed unsafe class MacMicrophone : IMicrophone
{
    private Sd.AudioCallback? _cb; // kept alive while native code holds it
    private Action<short[]>? _sink;
    public bool Running { get; private set; }

    public void Start(Action<short[]> onAudio)
    {
        _sink = onAudio;
        _cb ??= (p, n) =>
        {
            if (n <= 0) return;
            var a = new short[n];
            Marshal.Copy((IntPtr)p, a, 0, n);
            _sink?.Invoke(a);
        };
        if (Sd.sd_mic_start(_cb) != 0) throw new InvalidOperationException(Sd.LastError);
        Running = true;
    }

    public void Stop()
    {
        if (!Running) return;
        Sd.sd_mic_stop();
        Running = false;
    }

    public void Dispose() => Stop();
}

/// <summary>The caption at the bottom of the main screen.</summary>
internal sealed class MacCaption : ICaption
{
    public void Show(string text, CaptionState state) => Sd.sd_caption(text, state switch { CaptionState.Listening => 0, CaptionState.Finishing => 1, CaptionState.Claude => 3, _ => 2 });
    public void Hide() => Sd.sd_caption(null, 0);
}

/// <summary>The talk key: hold to talk. Names to macOS virtual key codes.</summary>
internal static class MacTalkKey
{
    private static readonly List<Sd.TapCallback> Callbacks = new(); // kept alive while native code holds them

    public static readonly IReadOnlyDictionary<string, int> Keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["fn"] = 63, ["globe"] = 63, ["right_option"] = 61, ["right_alt"] = 61, ["left_option"] = 58, ["right_cmd"] = 54, ["right_command"] = 54,
        ["right_ctrl"] = 62, ["right_control"] = 62, ["right_shift"] = 60,
        ["f13"] = 105, ["f14"] = 107, ["f15"] = 113, ["f16"] = 106, ["f17"] = 64, ["f18"] = 79, ["f19"] = 80,
    };

    /// <summary>Watch the key; false with the reason when it cannot be watched.</summary>
    public static bool Watch(string name, Dictation d, out string why, bool chat = false)
    {
        if (!Keys.TryGetValue(name, out var code)) { why = $"unknown key '{name}' (one of: {string.Join(", ", Keys.Keys)})"; return false; }
        Sd.TapCallback cb = what =>
        {
            switch (what)
            {
                case 1: d.KeyDown(chat); break;
                case 0: d.KeyUp(); break;
                case 2: d.Cancel(); break;
            }
        };
        Callbacks.Add(cb);
        if (Sd.sd_talk_key(code, cb) == 0) { why = Sd.LastError; return false; }
        why = "";
        return true;
    }
}

/// <summary>The Claude app on this Mac: a message typed into the chat that is open there, and sent. It can stay behind.</summary>
internal static class ClaudeApp
{
    public static Task Send(string text) => Task.Run(() =>
    {
        if (Sd.sd_chat_send("com.anthropic.claudefordesktop", text) == 0)
            throw new InvalidOperationException(Sd.LastError == "the app is not open" ? "the Claude app is not open" : Sd.LastError);
    });
}

/// <summary>Turning voice on in any of the Mac's modes: here (typed on this Mac) or sent to the paired PC.</summary>
internal static class MacVoiceSetup
{
    /// <summary>Dictation with the Mac's microphone, caption and talk key; null (with the reason logged) when it cannot start.</summary>
    public static Dictation? Start(Func<string, Task> type, string where, Func<string, Task>? toClaude = null, Func<string, Task>? toChat = null)
    {
        VoiceOptions o;
        try { o = VoiceOptions.Load(); }
        catch (Exception ex) { Host.Log.Error($"Voice: {ex.Message}"); return null; }
        // The key under your thumb goes to Claude; typing has the one beside the space bar.
        var claudeKey = toChat is null ? "" : o.ClaudeKey ?? (o.Key is "fn" or "globe" ? "right_option" : "fn");
        var key = o.Key ?? (claudeKey is "fn" or "globe" ? "right_option" : Host.VoiceHost.DefaultKey);
        if (claudeKey == key) claudeKey = "";
        var d = Host.VoiceHost.Create(o, new MacMicrophone(), new MacCaption(), type, out var why, toClaude, claudeKey.Length > 0 ? toChat : null);
        if (d is null) { Host.Log.Error($"Voice is off: {why}."); return null; }
        if (!MacTalkKey.Watch(key, d, out why)) { Host.Log.Error($"Voice is off: the talk key cannot be watched: {why}."); d.Dispose(); return null; }
        if (claudeKey.Length > 0 && !MacTalkKey.Watch(claudeKey, d, out why, chat: true)) { Host.Log.Error($"Voice: the Claude key cannot be watched: {why}."); claudeKey = ""; }
        if (Sd.sd_mic_access(1) == 0) Host.Log.Error("The microphone is not allowed for this app yet: System Settings > Privacy & Security > Microphone.");
        string Nice(string k) => k.Replace('_', ' ');
        Host.Log.Info(claudeKey.Length > 0
            ? $"Voice: hold {Nice(claudeKey)} and talk: it is sent to the chat open in Claude. Tap {Nice(claudeKey)} twice to keep listening: every pause sends. Hold {Nice(key)} to type {where} instead."
            : $"Voice: hold {Nice(key)} and talk; let go and it is typed {where}. Tap {Nice(key)} twice to keep listening.");
        Host.Log.Info($"Voice mode: {o.Mode} (NVIDIA: live nemotron-asr-streaming, fallback parakeet-ctc-1.1b).");
        if (toClaude is not null && o.TalkToClaude) Host.Log.Info("Voice: start with \"Claude, ...\" and it goes to the agents as your instruction instead of being typed.");
        if (key is "fn" or "globe" || claudeKey is "fn" or "globe") Host.Log.Info("Voice: if the fn/globe key opens emoji or dictation, set System Settings > Keyboard > \"Press globe key to\" to \"Do Nothing\".");
        return d;
    }
}
