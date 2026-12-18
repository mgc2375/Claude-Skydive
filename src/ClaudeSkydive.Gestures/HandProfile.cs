using System.Text.Json;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// What the recognizer measures on a hand, in one place, so calibration and recognition can never
/// disagree about what a number means.
/// </summary>
public readonly record struct HandFeatures(double X, double Y, double Size, double PinchIndex, double PinchMiddle, double[] Fingers)
{
    /// <param name="mirror">The webcam faces you: mirror so right is right.</param>
    public static HandFeatures From(Hand hand, double w, double h, bool mirror)
    {
        var p = hand.Points;
        double D(int a, int b) => Math.Sqrt(Math.Pow((p[a].X - p[b].X) / w, 2) + Math.Pow((p[a].Y - p[b].Y) / h, 2));
        double Reach(int tip, int pip) => D(Hand.Wrist, tip) / Math.Max(1e-6, D(Hand.Wrist, pip));
        var size = Math.Max(1e-4, D(Hand.Wrist, Hand.MiddleMcp));
        var x = (p[Hand.IndexMcp].X + p[Hand.MiddleMcp].X) / 2 / w;
        return new HandFeatures(mirror ? 1 - x : x, (p[Hand.IndexMcp].Y + p[Hand.MiddleMcp].Y) / 2 / h, size,
            D(Hand.ThumbTip, Hand.IndexTip) / size, D(Hand.ThumbTip, Hand.MiddleTip) / size,
            new[] { Reach(Hand.IndexTip, Hand.IndexPip), Reach(Hand.MiddleTip, Hand.MiddlePip), Reach(Hand.RingTip, Hand.RingPip), Reach(Hand.PinkyTip, Hand.PinkyPip) });
    }
}

/// <summary>
/// One person's hand: four settings they choose (speed, acceleration, steadiness, scroll speed) and what
/// <see cref="HandCalibration"/> measured. Zero means "not measured": the built-in value is used.
/// Saved as hand.json next to daemon.json.
/// </summary>
public sealed class HandProfile
{
    /// <summary>1 = a comfortable sweep of the hand crosses the whole screen.</summary>
    public double Speed { get; set; } = 1;
    /// <summary>0 = the same speed always; 1 = slow moves are very fine and flicks go far.</summary>
    public double Acceleration { get; set; } = 0.5;
    /// <summary>0 = raw and instant; 1 = very steady, slightly behind the hand.</summary>
    public double Steadiness { get; set; } = 0.5;
    /// <summary>1 = a comfortable stroke of the hand scrolls about a screen.</summary>
    public double ScrollSpeed { get; set; } = 1;

    /// <summary>How much a still hand wobbles in the camera (active-box units, after smoothing).</summary>
    public double Noise { get; set; }
    /// <summary>How far the hand sweeps comfortably (active-box widths).</summary>
    public double Reach { get; set; }
    /// <summary>How big the hand looks at the usual distance, so leaning in or out does not change the speed.</summary>
    public double HandSize { get; set; }
    public double PinchOn { get; set; }
    public double PinchOff { get; set; }
    public double RightPinchOn { get; set; }
    public double FingerUp { get; set; }
    public double FingerFold { get; set; }

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };
    public static string FilePath => Path.Combine(DaemonInfo.Directory, "hand.json");

    public static HandProfile Load(string? path = null)
    {
        try { return JsonSerializer.Deserialize<HandProfile>(File.ReadAllText(path ?? FilePath), Options) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
