using ClaudeSkydive.Gestures;

namespace ClaudeSkydive.Gestures.Tests;

public class GestureModelTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A person's version of a pose: tilted, nearer or further, somewhere in the picture, with tracking noise.</summary>
    private static Hand Human(string pose, Random rnd, double tilt, double size, DateTime at, double noise = 5)
    {
        var h = Hands.Pose(pose, 0, 0, at);
        double c = Math.Cos(tilt) * size, s = Math.Sin(tilt) * size;
        double n() => (rnd.NextDouble() - 0.5) * noise;
        return h with { Points = h.Points.Select(p => new Pt((float)(320 + (p.X - 320) * c - (p.Y - 300) * s + n()), (float)(260 + (p.X - 320) * s + (p.Y - 300) * c + n()))).ToArray() };
    }

    /// <summary>Someone following the training; which gesture they really do can differ from the one asked.</summary>
    private static readonly Lazy<GestureModel> Trained = new(() => Train().Result!);

    private static GestureTraining Train(Func<string, int, string>? does = null, int seed = 1)
    {
        var rnd = new Random(seed);
        var t = new GestureTraining();
        var s = t.Next(null, T0);
        var rep = -1; double tilt = 0, size = 1;
        for (var i = 1; i < 20000 && !s.Finished; i++)
        {
            if (s.Done != rep) { rep = s.Done; tilt = (rnd.NextDouble() - 0.5) * 0.6; size = 0.7 + rnd.NextDouble() * 0.5; }
            var at = T0.AddSeconds(i / 30.0);
            s = t.Next(Human(does?.Invoke(s.Gesture, s.Done) ?? s.Gesture, rnd, tilt, size, at), at);
        }
        Assert.True(s.Finished);
        return t;
    }

    [Fact]
    public void After_training_every_gesture_is_recognized_however_the_hand_is_held()
    {
        var m = Trained.Value;
        var rnd = new Random(99);
        foreach (var label in GestureModel.Labels)
        {
            Assert.True(m.Trusts(label), $"{label}: {string.Join(", ", m.Scores)}");
            var right = Enumerable.Range(0, 100).Count(_ => m.See(Human(label, rnd, (rnd.NextDouble() - 0.5) * 0.8, 0.6 + rnd.NextDouble() * 0.7, T0)) == label);
            Assert.True(right >= 95, $"{label}: {right}%");
        }
    }

    [Fact]
    public void The_other_hand_is_recognized_too()
    {
        var m = Trained.Value;
        foreach (var label in GestureModel.Labels)
        {
            var h = Hands.Pose(label);
            Assert.Equal(label, m.See(h with { Points = h.Points.Select(p => new Pt(640 - p.X, p.Y)).ToArray() }));
        }
    }

    [Fact]
    public void A_shape_that_was_never_shown_is_no_gesture()
    {
        var m = Trained.Value;
        var h = Hands.Pose("palm");
        var p = h.Points.ToArray();
        for (var i = 17; i <= 20; i++) p[i] = new Pt(p[i].X + 150, p[i].Y + 120);
        for (var i = 5; i <= 8; i++) p[i] = new Pt(p[i].X - 120, p[i].Y + 100);
        Assert.Null(m.See(h with { Points = p }));
    }

    [Fact]
    public void A_gesture_done_wrong_once_is_asked_for_again_and_does_not_spoil_the_model()
    {
        // The 12th repetition: an open hand whatever was asked (or a fist, if that was it).
        var t = Train((asked, rep) => rep == 11 ? asked == "palm" ? "fist" : "palm" : asked);
        Assert.All(GestureModel.Labels, l => Assert.True(t.Result!.Trusts(l), l));
        Assert.Equal(GestureTraining.Rounds * GestureModel.Labels.Length, t.Result!.Samples.Select(s => s.Rep).Distinct().Count());
        Assert.DoesNotContain(t.Result.Samples, s => s.Rep == 11);
        Assert.Contains(t.Result.Samples, s => s.Rep == GestureTraining.Rounds * GestureModel.Labels.Length);
    }

    [Fact]
    public void Two_gestures_done_the_same_way_are_not_trusted_and_training_still_ends()
    {
        var m = Train((asked, _) => asked == "two" ? "relaxed" : asked).Result!;
        Assert.False(m.Trusts("two"));
        Assert.True(m.Trusts("fist"));
    }

    [Fact]
    public void It_is_the_same_model_after_saving()
    {
        var path = Path.Combine(Path.GetTempPath(), $"model-{Guid.NewGuid():N}.json");
        try
        {
            var m = Trained.Value;
            m.Save(path);
            var again = GestureModel.Load(path)!;
            Assert.Equal(m.Samples.Count, again.Samples.Count);
            Assert.Equal(m.Scores.OrderBy(s => s.Label), again.Scores.OrderBy(s => s.Label));
            File.WriteAllText(path, "{\"version\":1,\"samples\":[{\"label\":\"palm\",\"rep\":0}]}");
            Assert.Null(GestureModel.Load(path));
        }
        finally { File.Delete(path); }
        Assert.Null(GestureModel.Load(path));
    }

    [Fact]
    public void With_a_model_the_recognizer_clicks_scrolls_stops_and_ignores_a_resting_hand()
    {
        var r = new GestureRecognizer { Model = Trained.Value };
        var rnd = new Random(4);
        var got = new List<GestureEvent>();
        var frame = 0;
        void Show(string pose, int frames, float dy = 0)
        {
            for (var i = 0; i < frames; i++)
            {
                var h = Human(pose, rnd, 0.1, 1, T0.AddMilliseconds(++frame * 33), 1.5);
                got.AddRange(r.Next(h with { Points = h.Points.Select(p => new Pt(p.X, p.Y + dy * i)).ToArray() }, 640, 480));
            }
        }
        int Count(GestureKind k) => got.Count(e => e.Kind == k);
        void Is(int want, GestureKind k) => Assert.True(Count(k) == want, $"{k}: {Count(k)}, not {want}. {string.Join(", ", got.Where(e => e.Kind != GestureKind.Move).Select(e => e.Describe))}");
        Show("relaxed", 60, -1);
        Assert.All(got, e => Assert.Equal(GestureKind.Move, e.Kind));
        Show("pinch", 10); Show("relaxed", 10);
        Assert.Equal((1, 1), (Count(GestureKind.Down), Count(GestureKind.Up)));
        Show("two", 12); Show("two", 20, -5); Show("relaxed", 10);
        Assert.True(Count(GestureKind.Scroll) > 5);
        Show("fist", 45);
        Is(1, GestureKind.Stop);
        Show("palm", 45);
        Is(1, GestureKind.Pause);
        Is(1, GestureKind.Down);
    }
}
