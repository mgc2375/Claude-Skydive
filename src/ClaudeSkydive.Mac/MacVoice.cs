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
    private static Sd.TapCallback? _cb; // kept alive while native code holds it

    public static readonly IReadOnlyDictionary<string, int> Keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["fn"] = 63, ["globe"] = 63, ["right_option"] = 61, ["right_alt"] = 61, ["left_option"] = 58, ["right_cmd"] = 54, ["right_command"] = 54,
        ["right_ctrl"] = 62, ["right_control"] = 62, ["right_shift"] = 60,
        ["f13"] = 105, ["f14"] = 107, ["f15"] = 113, ["f16"] = 106, ["f17"] = 64, ["f18"] = 79, ["f19"] = 80,
    };

    /// <summary>Watch the key; false with the reason when it cannot be watched.</summary>
    public static bool Watch(string name, Dictation d, out string why)
    {
        if (!Keys.TryGetValue(name, out var code)) { why = $"unknown key '{name}' (one of: {string.Join(", ", Keys.Keys)})"; return false; }
        _cb = what =>
        {
            switch (what)
            {
                case 1: d.KeyDown(); break;
                case 0: d.KeyUp(); break;
                case 2: d.Cancel(); break;
            }
        };
        if (Sd.sd_talk_key(code, _cb) == 0) { why = Sd.LastError; return false; }
        why = "";
        return true;
    }
}

/// <summary>Turning voice on in any of the Mac's modes: here (typed on this Mac) or sent to the paired PC.</summary>
internal static class MacVoiceSetup
{
    /// <summary>Dictation with the Mac's microphone, caption and talk key; null (with the reason logged) when it cannot start.</summary>
    public static Dictation? Start(Func<string, Task> type, string where, Func<string, Task>? toClaude = null)
    {
        VoiceOptions o;
        try { o = VoiceOptions.Load(); }
        catch (Exception ex) { Host.Log.Error($"Voice: {ex.Message}"); return null; }
        var key = o.Key ?? Host.VoiceHost.DefaultKey;
        var d = Host.VoiceHost.Create(o, new MacMicrophone(), new MacCaption(), type, out var why, toClaude);
        if (d is null) { Host.Log.Error($"Voice is off: {why}."); return null; }
        if (!MacTalkKey.Watch(key, d, out why)) { Host.Log.Error($"Voice is off: the talk key cannot be watched: {why}."); d.Dispose(); return null; }
        if (Sd.sd_mic_access(1) == 0) Host.Log.Error("The microphone is not allowed for this app yet: System Settings > Privacy & Security > Microphone.");
        Host.Log.Info($"Voice: hold {key} and talk; let go and it is typed {where}. Mode {o.Mode} (NVIDIA: live nemotron-asr-streaming, fallback parakeet-ctc-1.1b).");
        if (toClaude is not null && o.TalkToClaude) Host.Log.Info("Voice: start with \"Claude, ...\" and it goes to the agents as your instruction instead of being typed.");
        if (key is "fn" or "globe") Host.Log.Info("Voice: if the fn/globe key opens emoji or dictation, set System Settings > Keyboard > \"Press globe key to\" to \"Do Nothing\".");
        return d;
    }
}
