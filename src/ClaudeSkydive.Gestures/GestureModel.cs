using System.Text.Json;

namespace ClaudeSkydive.Gestures;

/// <summary>One recorded moment of a gesture: what it was, which repetition, and the hand's shape.</summary>
public sealed record GestureSample(string Label, int Rep, float[] Shape);

/// <summary>How well a gesture is told apart, from repetitions the model had not seen.</summary>
public sealed record GestureScore(string Label, double Right, string? MixedUpWith);

/// <summary>
/// One person's own gestures, learned from examples they recorded (<see cref="GestureTraining"/>). A hand is
/// compared with every example; the nearest few decide, and a hand unlike all of them is nothing at all.
/// "relaxed" is a gesture too, so a hand doing nothing is recognized as that. Only the shape of the hand is
/// kept (21 points, position, size and tilt taken out), never a picture. Saved as gesture-model.json.
/// </summary>
public sealed class GestureModel
{
    /// <summary>The gestures, in the order they are first asked for.</summary>
    public static readonly string[] Labels = { "palm", "relaxed", "two", "point", "fist", "rock", "pinch", "pinch-middle" };
    private const int Near = 5;

    private readonly GestureSample[] _samples;
    private readonly float[] _scale;
    private readonly Dictionary<string, double> _limit = new();
    private readonly Dictionary<string, GestureScore> _scores;

    public IReadOnlyList<GestureSample> Samples => _samples;
    public IReadOnlyCollection<GestureScore> Scores => _scores.Values;
    /// <summary>Good enough to decide this gesture; otherwise the built-in rule does.</summary>
    public bool Trusts(string label) => _scores.TryGetValue(label, out var s) && s.Right >= 0.75;

    public GestureModel(IEnumerable<GestureSample> samples)
    {
        _samples = samples.ToArray();
        if (_samples.Length == 0) throw new ArgumentException("a model needs examples");
        _scale = Scale(_samples);
        foreach (var of in _samples.GroupBy(s => s.Label))
        {
            // How far a new repetition of this gesture lands from the others: much further is something else.
            var far = of.Select(s => of.Where(o => o.Rep != s.Rep).Select(o => Distance(s.Shape, o.Shape)).DefaultIfEmpty(1).Min()).OrderBy(d => d).ToList();
            _limit[of.Key] = Math.Max(0.5, 1.5 * far[(int)((far.Count - 1) * 0.95)]);
        }
        _scores = Score();
    }

    /// <summary>The gesture this hand makes, or null when it is none of them.</summary>
    public string? See(Hand hand) => See(Shape(hand), -1);

    private string? See(float[] shape, int withoutRep)
    {
        var best = new (double D, string L)[Near];
        Array.Fill(best, (double.MaxValue, ""));
        foreach (var s in _samples)
        {
            if (s.Rep == withoutRep) continue;
            var d = Distance(shape, s.Shape);
            if (d >= best[^1].D) continue;
            var i = Near - 1;
            while (i > 0 && best[i - 1].D > d) { best[i] = best[i - 1]; i--; }
            best[i] = (d, s.Label);
        }
        var top = best.Where(b => b.L != "").GroupBy(b => b.L).OrderByDescending(g => g.Count()).ThenBy(g => g.Min(b => b.D)).FirstOrDefault();
        if (top is null || top.Count() * 2 <= Near) return null; // the nearest examples do not agree
        return top.Min(b => b.D) <= _limit.GetValueOrDefault(top.Key, double.MaxValue) ? top.Key : null;
    }

    private Dictionary<string, GestureScore> Score() => _samples.GroupBy(s => s.Label).ToDictionary(g => g.Key, g =>
    {
        var seen = g.Select(s => See(s.Shape, s.Rep)).ToList();
        var wrong = seen.Where(l => l is not null && l != g.Key).GroupBy(l => l!).OrderByDescending(w => w.Count()).FirstOrDefault();
        return new GestureScore(g.Key, seen.Count(l => l == g.Key) / (double)seen.Count, wrong is not null && wrong.Count() * 20 >= seen.Count ? wrong.Key : null);
    });

    /// <summary>Repetitions that look like a different gesture from the other repetitions: done too late, or the wrong one.</summary>
    public IReadOnlyList<int> OddReps() => _samples.GroupBy(s => s.Rep)
        .Where(r => r.Count(s => See(s.Shape, s.Rep) == s.Label) < 0.5 * r.Count()).Select(r => r.Key).ToList();

    /// <summary>The hand's shape alone: wrist at 0, palm length 1, fingers up, thumb always on the same side.</summary>
    public static float[] Shape(Hand hand)
    {
        var p = hand.Points;
        var w = p[Hand.Wrist];
        double L(int a, int b) => Math.Sqrt(Math.Pow(p[a].X - p[b].X, 2) + Math.Pow(p[a].Y - p[b].Y, 2));
        var size = Math.Max(1e-3, (L(Hand.Wrist, Hand.IndexMcp) + L(Hand.Wrist, Hand.MiddleMcp) + L(Hand.Wrist, Hand.PinkyMcp)) / 3);
        double ux = p[Hand.MiddleMcp].X - w.X, uy = p[Hand.MiddleMcp].Y - w.Y, un = Math.Max(1e-3, Math.Sqrt(ux * ux + uy * uy));
        ux /= un; uy /= un;
        (double X, double Y) At(int i) { double x = (p[i].X - w.X) / size, y = (p[i].Y - w.Y) / size; return (x * -uy + y * ux, x * ux + y * uy); }
        var flip = At(Hand.IndexMcp).X > At(Hand.PinkyMcp).X ? -1 : 1;
        var shape = new List<float>(46);
        for (var i = 1; i < 21; i++) { var (x, y) = At(i); shape.Add((float)Math.Round(x * flip, 4)); shape.Add((float)Math.Round(y, 4)); }
        foreach (var (tip, pip) in new[] { (Hand.IndexTip, Hand.IndexPip), (Hand.MiddleTip, Hand.MiddlePip), (Hand.RingTip, Hand.RingPip), (Hand.PinkyTip, Hand.PinkyPip) })
            shape.Add((float)Math.Round(L(Hand.Wrist, tip) / Math.Max(1e-3, L(Hand.Wrist, pip)), 4));
        shape.Add((float)Math.Round(L(Hand.ThumbTip, Hand.IndexTip) / size, 4));
        shape.Add((float)Math.Round(L(Hand.ThumbTip, Hand.MiddleTip) / size, 4));
        return shape.ToArray();
    }

    /// <summary>Each measure in units of how much it varies while one gesture is being made.</summary>
    private static float[] Scale(GestureSample[] samples)
    {
        var n = samples[0].Shape.Length;
        var sum = new double[n];
        foreach (var g in samples.GroupBy(s => s.Label))
            for (var i = 0; i < n; i++)
            {
                var mean = g.Average(s => s.Shape[i]);
                sum[i] += g.Sum(s => (s.Shape[i] - mean) * (s.Shape[i] - mean));
            }
        return sum.Select(v => (float)(1 / Math.Max(0.05, Math.Sqrt(v / samples.Length)))).ToArray();
    }

    private double Distance(float[] a, float[] b)
    {
        var sum = 0f;
        for (var i = 0; i < _scale.Length; i++) { var d = (a[i] - b[i]) * _scale[i]; sum += d * d; }
        return Math.Sqrt(sum / _scale.Length);
    }

    private sealed record File1(int Version, GestureSample[] Samples);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static string FilePath => Path.Combine(DaemonInfo.Directory, "gesture-model.json");

    /// <summary>The saved model, or null when there is none (or it cannot be used): then the built-in rules decide.</summary>
    public static GestureModel? Load(string? path = null)
    {
        try
        {
            var f = JsonSerializer.Deserialize<File1>(File.ReadAllText(path ?? FilePath), Options);
            return f is { Version: 1, Samples.Length: > 0 } && f.Samples.All(s => s.Shape?.Length == 46 && Labels.Contains(s.Label)) ? new GestureModel(f.Samples) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public void Save(string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new File1(1, _samples), Options));
        File.Move(tmp, path, overwrite: true);
    }

    public static void Forget(string? path = null) { try { File.Delete(path ?? FilePath); } catch (IOException) { } }
}
