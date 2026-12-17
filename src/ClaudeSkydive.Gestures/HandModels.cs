namespace ClaudeSkydive.Gestures;

/// <summary>
/// The two MediaPipe models (Apache-2.0, as published by OpenCV), fetched once into models/hands next
/// to daemon.json. About 8 MB together.
/// </summary>
public static class HandModels
{
    public const string Palm = "palm_detection_mediapipe_2023feb.onnx", Hand = "handpose_estimation_mediapipe_2023feb.onnx";
    private static readonly (string File, string Url, long MinBytes)[] Files =
    {
        (Palm, "https://huggingface.co/opencv/palm_detection_mediapipe/resolve/main/palm_detection_mediapipe_2023feb.onnx", 3_000_000),
        (Hand, "https://huggingface.co/opencv/handpose_estimation_mediapipe/resolve/main/handpose_estimation_mediapipe_2023feb.onnx", 3_000_000),
    };

    public static string Folder => Path.Combine(DaemonInfo.Directory, "models", "hands");

    /// <summary>The model folder, downloading what is missing. Throws with the reason when it cannot.</summary>
    public static async Task<string> EnsureAsync(Action<string>? say, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        foreach (var (file, url, min) in Files)
        {
            var path = Path.Combine(Folder, file);
            if (File.Exists(path) && new FileInfo(path).Length >= min) continue;
            say?.Invoke($"downloading {file}...");
            var tmp = path + ".part";
            await using (var src = await http.GetStreamAsync(url, ct).ConfigureAwait(false))
            await using (var dst = File.Create(tmp))
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            if (new FileInfo(tmp).Length < min) { File.Delete(tmp); throw new IOException($"{file} downloaded incomplete from {url}"); }
            File.Move(tmp, path, overwrite: true);
        }
        return Folder;
    }
}
