using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeSkydive.Remote;

/// <summary>
/// The NVIDIA layer's settings: nvidia.json next to daemon.json, and the NVIDIA_API_KEY environment
/// variable for the key. Nothing leaves the machine unless there is a key AND share_screen is true.
/// </summary>
public sealed class NvidiaOptions
{
    public string? ApiKey { get; set; }
    /// <summary>Send screen images to NVIDIA at all. Off unless set: screens may show client work.</summary>
    public bool ShareScreen { get; set; }
    /// <summary>OpenAI-compatible endpoint (chat, models, embeddings).</summary>
    public string BaseUrl { get; set; } = "https://integrate.api.nvidia.com/v1";
    /// <summary>NVIDIA's vision services (OCR).</summary>
    public string CvUrl { get; set; } = "https://ai.api.nvidia.com/v1/cv";
    /// <summary>Stay under the free tier's limit (about 40 a minute).</summary>
    public int RequestsPerMinute { get; set; } = 35;
    public int TimeoutMs { get; set; } = 20_000;
    /// <summary>Each role's model; omitted = the first available from the built-in preference list.</summary>
    public Dictionary<string, string>? Models { get; set; }
    /// <summary>Describe screen changes in words as they happen (looks can then skip the image).</summary>
    public bool Digest { get; set; } = true;
    /// <summary>Looks skip the image when a fresh description says what changed.</summary>
    public bool DigestInsteadOfImage { get; set; } = true;
    /// <summary>Read text with NVIDIA's OCR when the PC's own reader cannot find what was asked for.</summary>
    public bool HardReading { get; set; } = true;

    [JsonIgnore] public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public static string FilePath => Path.Combine(DaemonInfo.Directory, "nvidia.json");

    public static NvidiaOptions Load()
    {
        NvidiaOptions o;
        try { o = File.Exists(FilePath) ? JsonSerializer.Deserialize<NvidiaOptions>(File.ReadAllText(FilePath), Lenient) ?? new() : new(); }
        catch (Exception ex) { throw new InvalidOperationException($"{FilePath} could not be read: {ex.Message}"); }
        if (Environment.GetEnvironmentVariable("NVIDIA_API_KEY") is { Length: > 0 } key) o.ApiKey = key;
        if (Environment.GetEnvironmentVariable("CLAUDE_SKYDIVE_NVIDIA_SHARE_SCREEN") is { Length: > 0 } share) o.ShareScreen = share is "1" or "true" or "yes";
        return o;
    }

    private static readonly JsonSerializerOptions Lenient = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
