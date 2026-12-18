using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeSkydive.Voice;

/// <summary>
/// voice.json next to daemon.json. The NVIDIA key is the one in nvidia.json (or NVIDIA_API_KEY).
/// Audio leaves the machine only while the talk key is held, and only when voice is turned on.
/// </summary>
public sealed class VoiceOptions
{
    /// <summary>auto (live, and the short-uploads fallback if live cannot connect), live, or chunks.</summary>
    public string Mode { get; set; } = "auto";
    /// <summary>The key to hold while talking. Default: right_ctrl on Windows; on macOS fn, or right_option where fn talks to Claude.</summary>
    public string? Key { get; set; }
    /// <summary>macOS: the key that sends what you say to the chat open in the Claude app. Default fn; "" = none.</summary>
    public string? ClaudeKey { get; set; }
    /// <summary>Listening on for Claude (two taps): a pause this long ends what you said and sends it.</summary>
    public int PauseMs { get; set; } = 1200;
    /// <summary>Listening on stops by itself after this long without a word.</summary>
    public int ListenMinutes { get; set; } = 15;
    public string Language { get; set; } = "en-US";
    /// <summary>NVIDIA's hosted Riva endpoint (gRPC).</summary>
    public string GrpcUrl { get; set; } = "https://grpc.nvcf.nvidia.com:443";
    /// <summary>The same service's plain HTTPS upload route.</summary>
    public string HttpUrl { get; set; } = "https://grpc.nvcf.nvidia.com/v1/audio/transcriptions";
    /// <summary>Live: nemotron-asr-streaming (English, real time, punctuation).</summary>
    public string LiveFunctionId { get; set; } = "bb0837de-8c7b-481f-9ec8-ef5663e9c1fa";
    /// <summary>Short uploads: parakeet-ctc-1.1b-asr (English; measured: every word right, 0.4-0.8 s per request).</summary>
    public string ChunkFunctionId { get; set; } = "1598d209-5e27-4d3c-8079-4751568b1081";
    /// <summary>Short uploads: how often the words on screen are refreshed while talking.</summary>
    public int ChunkIntervalMs { get; set; } = 500;
    /// <summary>The free tier's limit is about 40 requests a minute for the key: stay under it.</summary>
    public int RequestsPerMinute { get; set; } = 35;
    /// <summary>How long live may take to answer before the fallback is used.</summary>
    public int LiveConnectTimeoutMs { get; set; } = 3000;
    /// <summary>How long live may take to settle the text once you stop, before the fallback does it instead.</summary>
    public int LiveFinishTimeoutMs { get; set; } = 5000;
    /// <summary>Silence sent to live before your voice: it misses a first word that starts at once (measured: "The").</summary>
    public int LiveLeadMs { get; set; } = 300;
    /// <summary>A press shorter than this is a tap, not dictation (nothing is sent).</summary>
    public int MinHoldMs { get; set; } = 250;
    /// <summary>Still listen this long after the key comes up: people let go on their last word.</summary>
    public int TailMs { get; set; } = 250;
    /// <summary>Keep the microphone open this long after talking, so the next start is instant (0 = close at once).</summary>
    public int KeepMicSeconds { get; set; } = 20;
    /// <summary>Spoken "new line", "new paragraph", "scratch that".</summary>
    public bool Commands { get; set; } = true;
    /// <summary>Add a space after the text, so the next dictation joins on.</summary>
    public bool TrailingSpace { get; set; } = true;
    /// <summary>Start with "Claude, ..." and it goes to the agents as your instruction, instead of being typed.</summary>
    public bool TalkToClaude { get; set; } = true;
    /// <summary>Words and names to hear right (project names, people, "Revit", "FD30S"). Live favours them as it listens.</summary>
    public List<string> Words { get; set; } = new();
    /// <summary>How strongly live favours those words.</summary>
    public float WordBoost { get; set; } = 20;
    /// <summary>Fixes applied to what was heard, whole words, any case: {"rebit": "Revit"}. Both ways of hearing use them.</summary>
    public Dictionary<string, string> Replace { get; set; } = new();
    /// <summary>Show the words in a caption while talking.</summary>
    public bool Caption { get; set; } = true;

    [JsonIgnore] public string? ApiKey { get; set; }
    [JsonIgnore] public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public static string FilePath => Path.Combine(DaemonInfo.Directory, "voice.json");

    public static VoiceOptions Load()
    {
        VoiceOptions o;
        try { o = File.Exists(FilePath) ? JsonSerializer.Deserialize<VoiceOptions>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (Exception ex) { throw new InvalidOperationException($"{FilePath} could not be read: {ex.Message}"); }
        o.ApiKey = Remote.NvidiaOptions.Load().ApiKey;
        return o;
    }

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
