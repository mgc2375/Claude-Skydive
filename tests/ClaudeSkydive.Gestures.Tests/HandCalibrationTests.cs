using ClaudeSkydive.Gestures;

namespace ClaudeSkydive.Gestures.Tests;

public class HandCalibrationTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Someone doing what each step asks, 30 times a second, with a wobbly hand.</summary>
    private static HandCalibration Do(Func<CalibrationStatus, double, Hand?> person, out CalibrationStatus last, HandProfile? start = null)
    {
        var c = new HandCalibration(start ?? new HandProfile());
        var s = c.Next(null, 640, 480, T0);
        for (var i = 1; i < 6000 && !s.Done; i++) s = c.Next(person(s, i / 30.0), 640, 480, T0.AddSeconds(i / 30.0));
        last = s;
        return c;
    }

    private static Hand Obedient(CalibrationStatus s, double t, Random rnd)
    {
        float n() => (float)(rnd.NextDouble() - 0.5) * 2;
        var beat = t % 1.5 < 0.6;
        return s.Title switch
        {
            "Sweep" => Hands.Pose("palm", (float)(130 * Math.Sin(t * 3)) + n(), n()),
            "Click" => Hands.Pose(beat ? "pinch" : "palm", n(), n()),
            "Right click" => Hands.Pose(beat ? "pinch-middle" : "palm", n(), n()),
            "Fist" => Hands.Pose("fist", n(), n()),
            _ => Hands.Pose("palm", n(), n()),
        };
    }

    [Fact]
    public void Doing_every_gesture_gives_a_profile_that_recognizes_them()
    {
        var rnd = new Random(1);
        var c = Do((s, t) => Obedient(s, t, rnd), out var last);
        Assert.True(last.Done);
        Assert.Empty(c.Skipped);
        var p = c.Result;
        Assert.InRange(p.Reach, 0.5, 0.8);        // 260 of the 384 pixel box
        Assert.InRange(p.Noise, 0.0001, 0.01);
        Assert.True(p.PinchOff >= p.PinchOn + 0.1);
        Assert.True(p.FingerFold < p.FingerUp);

        var r = new GestureRecognizer();
        r.Apply(p);
        var got = new List<GestureEvent>();
        var ms = 0;
        void Show(string pose, int frames) { for (var i = 0; i < frames; i++) got.AddRange(r.Next(Hands.Pose(pose, 0, 0, T0.AddMilliseconds(ms += 33)), 640, 480)); }
        Show("palm", 10);
        Assert.DoesNotContain(got, e => e.Kind == GestureKind.Down);
        Show("pinch", 8); Show("palm", 5);
        Assert.Equal(new[] { GestureKind.Down, GestureKind.Up }, got.Where(e => e.Kind is GestureKind.Down or GestureKind.Up).Select(e => e.Kind));
        Show("fist", 45);
        Assert.Contains(got, e => e.Kind == GestureKind.Stop);
    }

    [Fact]
    public void A_step_that_was_not_done_keeps_its_old_value_and_the_rest_still_counts()
    {
        var rnd = new Random(2);
        var c = Do((s, t) => s.Title == "Right click" ? Hands.Pose("palm") : Obedient(s, t, rnd), out var last, new HandProfile { RightPinchOn = 0.21, Speed = 1.7 });
        Assert.True(last.Done);
        Assert.Equal(new[] { "Right click" }, c.Skipped);
        Assert.Equal(0.21, c.Result.RightPinchOn);
        Assert.Equal(1.7, c.Result.Speed);
        Assert.True(c.Result.PinchOn > 0);
    }

    [Fact]
    public void Time_waits_while_no_hand_is_in_view()
    {
        var c = new HandCalibration(new HandProfile());
        CalibrationStatus s = c.Next(null, 640, 480, T0);
        for (var i = 1; i < 600; i++) s = c.Next(null, 640, 480, T0.AddSeconds(i / 30.0));
        Assert.Equal((1, 0.0, false), (s.Step, s.Progress, s.Hand));
    }

    [Fact]
    public void The_profile_survives_saving_and_a_broken_file_is_just_the_defaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hand-{Guid.NewGuid():N}.json");
        try
        {
            new HandProfile { Speed = 1.4, PinchOn = 0.22 }.Save(path);
            var p = HandProfile.Load(path);
            Assert.Equal((1.4, 0.22), (p.Speed, p.PinchOn));
            File.WriteAllText(path, "{ nope");
            Assert.Equal(1, HandProfile.Load(path).Speed);
        }
        finally { File.Delete(path); }
    }
}

public class PointerFeelTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static List<double> Slide(GestureRecognizer r, double pxPerFrame, int frames, Func<Hand, Hand>? shape = null)
    {
        var xs = new List<double>();
        for (var i = 0; i < frames + 10; i++)
        {
            var h = Hands.Pose("palm", (float)(-pxPerFrame * Math.Max(0, i - 10)), 0, T0.AddMilliseconds(i * 33));
            r.Next(shape is null ? h : shape(h), 640, 480);
            xs.Add(r.LastX);
        }
        return xs;
    }

    [Fact]
    public void A_very_slow_move_is_followed_all_the_way_without_sticking()
    {
        // 0.5 px a frame: 0.04 of the box a second, the speed of lining up on a small button.
        var xs = Slide(new GestureRecognizer(), 0.5, 150);
        var moving = xs.Skip(60).ToList(); // past the leash
        for (var i = 5; i < moving.Count; i++)
            Assert.InRange(moving[i] - moving[i - 5], 0.0005, 0.01); // always under way, never a jump
    }

    [Fact]
    public void Speed_scales_the_travel()
    {
        GestureRecognizer slow = new(), fast = new();
        slow.Apply(new HandProfile { Speed = 0.5 });
        fast.Apply(new HandProfile { Speed = 1 });
        var a = Slide(slow, 3, 30)[^1] - 0.5;
        var b = Slide(fast, 3, 30)[^1] - 0.5;
        Assert.InRange(b / a, 1.9, 2.1);
    }

    [Fact]
    public void Steadier_means_a_longer_leash()
    {
        GestureRecognizer raw = new(), steady = new();
        raw.Apply(new HandProfile { Steadiness = 0, Noise = 0.004 });
        steady.Apply(new HandProfile { Steadiness = 1, Noise = 0.004 });
        Assert.True(steady.StillMargin > 2 * raw.StillMargin);
    }

    [Fact]
    public void The_same_movement_goes_as_far_when_the_hand_is_nearer_the_camera()
    {
        // Twice as near: the hand is twice as big and its movement covers twice the pixels.
        Hand Bigger(Hand h) => new(h.Points.Select(p => new Pt(320 + (p.X - 320) * 2, 240 + (p.Y - 240) * 2)).ToArray(), h.Score, h.At);
        var size = HandFeatures.From(Hands.Pose("palm"), 640, 480, true).Size;
        GestureRecognizer far = new(), near = new();
        far.Apply(new HandProfile { HandSize = size, Acceleration = 0 });
        near.Apply(new HandProfile { HandSize = size, Acceleration = 0 });
        var a = Slide(far, 2, 40)[^1] - 0.5;
        var b = Slide(near, 2, 40, Bigger)[^1] - 0.5;
        Assert.InRange(b / a, 0.9, 1.15);
    }

    [Fact]
    public void A_half_curled_hand_is_not_an_emergency_stop()
    {
        var r = new GestureRecognizer();
        var got = new List<GestureEvent>();
        for (var i = 0; i < 60; i++)
        {
            var p = Hands.Pose("fist", 0, 0, T0.AddMilliseconds(i * 33));
            // Fingertips level with their middle joints: relaxed, not a fist.
            var pts = p.Points.ToArray();
            foreach (var tip in new[] { 8, 12, 16, 20 }) pts[tip] = new Pt(pts[tip - 2].X, pts[tip - 2].Y - 6);
            got.AddRange(r.Next(new Hand(pts, 0.99, p.At), 640, 480));
        }
        Assert.DoesNotContain(got, e => e.Kind is GestureKind.Stop or GestureKind.Pause);
    }
}
