using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Tests;

namespace ClaudeSkydive.Gestures.Tests;

public class LaserTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private static List<GestureEvent> Run(GestureRecognizer r, IEnumerable<(string Pose, float Dx, int Ms)> frames)
    {
        var all = new List<GestureEvent>();
        foreach (var (pose, dx, ms) in frames) all.AddRange(r.Next(Hands.Pose(pose, dx, 0, T0.AddMilliseconds(ms)), 640, 480));
        return all;
    }

    private static IEnumerable<(string, float, int)> Hold(string pose, int from, int to, float dx = 0)
    {
        for (var ms = from; ms <= to; ms += 33) yield return (pose, dx, ms);
    }

    [Fact]
    public void The_rock_sign_puts_the_laser_on_the_mouse_pointer()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("rock", 0, 1000).Concat(Hold("point", 1033, 1200)).Concat(Hold("point", 1233, 1500, dx: -60)));
        Assert.True(r.Laser);
        var laser = e.Where(x => x.Kind == GestureKind.Laser).ToList();
        var moves = e.Where(x => x.Kind == GestureKind.Move).ToList();
        Assert.True(moves.Count > 2);
        Assert.True(laser[^1].X > laser[0].X); // mirrored
        // Wherever the mouse goes, the dot goes.
        Assert.All(moves, m => Assert.Contains(laser, l => l.X == m.X && l.Y == m.Y));
        // And the rock sign again turns it off.
        var off = Run(r, Hold("rock", 1533, 2600));
        Assert.False(r.Laser);
        Assert.Contains(off, x => x.Kind == GestureKind.LaserOff);
    }

    [Fact]
    public void In_the_app_the_rock_sign_only_ever_turns_it_on()
    {
        var r = new GestureRecognizer { Laser = true, RockTurnsOff = false };
        var e = Run(r, Hold("rock", 0, 2500).Concat(Hold("rock", 2533, 3200, dx: -60)));
        Assert.True(r.Laser);
        Assert.DoesNotContain(e, x => x.Kind == GestureKind.LaserOff);
        Assert.Equal(Tip(Hands.Pose("rock", -60)).X, r.LastX, 2); // and the pointer keeps following
        r.Laser = false;
        Run(r, Hold("rock", 4000, 7500)); // one long hold turns it on once
        Assert.True(r.Laser);
    }

    /// <summary>Where the laser has always put the fingertip: straight from the camera's active box.</summary>
    private static (double X, double Y) Tip(Hand h)
    {
        var (x0, y0, x1, y1) = new GestureRecognizer().Active;
        return (Math.Clamp(((640 - h.Points[Hand.IndexTip].X) / 640 - x0) / (x1 - x0), 0, 1), Math.Clamp((h.Points[Hand.IndexTip].Y / 480 - y0) / (y1 - y0), 0, 1));
    }

    [Fact]
    public void The_mouse_is_exactly_where_the_fingertip_points()
    {
        var r = new GestureRecognizer { Laser = true };
        foreach (var dx in new[] { 0f, -80f, 60f })
        {
            var t = (int)(dx + 200) * 100;
            Run(r, Hold("point", t, t + 600, dx));
            var (x, y) = Tip(Hands.Pose("point", dx));
            Assert.Equal(x, r.LastX, 2);
            Assert.Equal(y, r.LastY, 2);
        }
    }

    [Fact]
    public void Nothing_but_a_press_ever_changes_where_the_finger_points()
    {
        // Whatever the hand looks like on the way, frame for frame what the plain laser did: the filtered fingertip.
        var r = new GestureRecognizer { Laser = true };
        OneEuro fx = new(minCutoff: 1.5, beta: 12), fy = new(minCutoff: 1.5, beta: 12);
        var rnd = new Random(8);
        var (x0, y0, x1, y1) = r.Active;
        for (var i = 0; i < 600; i++)
        {
            var at = T0.AddMilliseconds(i * 33);
            var pose = (i / 7 % 4) switch { 0 => "point", 1 => "relaxed", 2 => "palm", _ => i % 3 == 0 ? "two" : "relaxed" };
            var h = Hands.Pose(pose, (float)(70 * Math.Sin(i / 20.0)), (float)(40 * Math.Sin(i / 13.0)), at);
            h = h with { Points = h.Points.Select(p => new Pt(p.X + (float)rnd.NextDouble() * 2, p.Y + (float)rnd.NextDouble() * 2)).ToArray() };
            // The thumb wanders near the index finger, as it does on a resting hand, without pinching.
            h.Points[4] = new Pt(h.Points[8].X - 85 - 15 * MathF.Sin(i / 3f), h.Points[8].Y + 20);
            var tip = h.Points[8];
            var x = fx.Filter(Math.Clamp(((640 - tip.X) / 640 - x0) / (x1 - x0), 0, 1), at);
            var y = fy.Filter(Math.Clamp((tip.Y / 480 - y0) / (y1 - y0), 0, 1), at);
            var e = r.Next(h, 640, 480);
            Assert.DoesNotContain(e, k => k.Kind is GestureKind.Down or GestureKind.InkDown or GestureKind.Scroll);
            Assert.InRange(Math.Abs(r.LastX - x) + Math.Abs(r.LastY - y), 0, 0.0011); // less than that is not sent
        }
    }

    /// <summary>The finger bends towards the thumb over a few frames, taking its tip well away from the target.</summary>
    private static Hand Bend(double how, float dx, int ms)
    {
        Pt[] a = Hands.Pose("point", dx).Points, p = a.ToArray();
        var thumb = new Pt(a[5].X - 45, a[5].Y - 45);
        Pt Mix(Pt u, Pt v, double k) => new((float)(u.X + (v.X - u.X) * k), (float)(u.Y + (v.Y - u.Y) * k));
        p[4] = Mix(new Pt(a[5].X - 80, a[5].Y + 20), thumb, how);
        p[8] = Mix(a[8], thumb, how * 0.97);
        p[7] = Mix(a[7], new Pt(a[5].X - 25, a[5].Y - 65), how);
        return new Hand(p, 1, T0.AddMilliseconds(ms));
    }

    [Fact]
    public void A_click_lands_where_the_finger_pointed_before_it_bent()
    {
        var r = new GestureRecognizer { Laser = true };
        var e = new List<GestureEvent>();
        var ms = 0;
        void Show(double how, int frames, float dx = 0) { for (var i = 0; i < frames; i++) e.AddRange(r.Next(Bend(how, dx, ms += 33), 640, 480)); }
        Show(0, 20);
        var (aimX, aimY) = (r.LastX, r.LastY);
        foreach (var how in new[] { 0.25, 0.5, 0.75 }) Show(how, 1);
        Show(1, 10);
        foreach (var how in new[] { 0.75, 0.5, 0.25 }) Show(how, 1);
        var down = Assert.Single(e, x => x.Kind == GestureKind.Down);
        var up = Assert.Single(e, x => x.Kind == GestureKind.Up);
        Assert.InRange(Math.Abs(down.X - aimX) + Math.Abs(down.Y - aimY), 0, 0.12);
        Assert.Equal((down.X, down.Y), (up.X, up.Y)); // a click, not a tiny drag
        Show(0, 25);
        Assert.Equal(aimX, r.LastX, 2); // and back under the fingertip
        Assert.Equal(aimY, r.LastY, 2);
    }

    [Fact]
    public void Two_fingers_up_just_point()
    {
        var r = new GestureRecognizer { Laser = true };
        var e = Run(r, Hold("two", 0, 600).Concat(Enumerable.Range(0, 20).Select(i => ("two", -4f * i, 633 + i * 33))));
        Assert.DoesNotContain(e, x => x.Kind is GestureKind.Scroll or GestureKind.Pan);
        Assert.Equal(Tip(Hands.Pose("two", -76)).X, r.LastX, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Thumb_index_and_middle_together_is_a_click(bool laser)
    {
        // Index and middle tips close together, the thumb between them and a little nearer the middle one.
        Hand Three(int ms)
        {
            var h = Hands.Pose("pinch-three", at: T0.AddMilliseconds(ms));
            h.Points[12] = new Pt(h.Points[8].X + 14, h.Points[8].Y);
            h.Points[4] = new Pt(h.Points[8].X + 10, h.Points[8].Y + 4);
            return h;
        }
        var r = new GestureRecognizer { Laser = laser };
        var e = Run(r, Hold("two", 0, 150));
        for (var ms = 183; ms < 500; ms += 33) e.AddRange(r.Next(Three(ms), 640, 480));
        e.AddRange(Run(r, Hold("two", 533, 700)));
        Assert.Equal(MouseButton.Left, Assert.Single(e, x => x.Kind == GestureKind.Down).Button);
        Assert.Single(e, x => x.Kind == GestureKind.Up);
        Assert.DoesNotContain(e, x => x.Kind == GestureKind.InkDown);
    }

    [Fact]
    public void The_middle_pinch_draws_while_the_laser_is_on_and_never_right_clicks()
    {
        var r = new GestureRecognizer { Laser = true };
        var e = Run(r, Hold("palm", 0, 300).Concat(Hold("pinch-middle", 333, 600)).Concat(Hold("pinch-middle", 633, 900, dx: -40)).Concat(Hold("palm", 933, 1100, dx: -40)));
        var from = e.FindIndex(x => x.Kind == GestureKind.InkDown);
        var to = e.FindIndex(x => x.Kind == GestureKind.InkUp);
        Assert.True(from >= 0 && to > from);
        Assert.Contains(e.Skip(from).Take(to - from), x => x.Kind == GestureKind.Laser);
        Assert.DoesNotContain(e, x => x.Kind is GestureKind.Down or GestureKind.Up);
        // Losing the hand mid-stroke ends the stroke.
        Run(r, Hold("palm", 1133, 1300).Concat(Hold("pinch-middle", 1333, 1600)));
        Assert.Contains(r.Next(null, 640, 480), x => x.Kind == GestureKind.InkUp);
        Assert.DoesNotContain(Run(r, Hold("palm", 2000, 2300)), x => x.Kind is GestureKind.Down or GestureKind.Up);
    }

    [Fact]
    public void The_dot_stays_on_while_the_hand_is_still()
    {
        var e = Run(new GestureRecognizer { Laser = true }, Hold("relaxed", 0, 4000));
        Assert.InRange(e.Count(x => x.Kind == GestureKind.Laser), 7, 12); // twice a second; it would fade after 1.5 s
    }

    [Fact]
    public void The_trail_fades_quickly_and_ink_stays_a_few_seconds()
    {
        var now = T0;
        var m = new LaserModel { Clock = () => now };
        m.Move(new PointPx(100, 100));
        now += TimeSpan.FromMilliseconds(100); m.Move(new PointPx(120, 100));
        now += TimeSpan.FromMilliseconds(100); m.InkDown(new PointPx(140, 100)); m.Move(new PointPx(160, 110)); m.Move(new PointPx(180, 120)); m.InkUp();
        var f = m.Snapshot();
        Assert.Equal(new PointPx(180, 120), f.Dot);
        Assert.True(f.Trail.Count >= 4);
        Assert.True(f.Trail[0].Alpha < f.Trail[^1].Alpha); // older is fainter
        Assert.Single(f.Ink);
        Assert.Equal(3, f.Ink[0].Points.Count);

        now += TimeSpan.FromSeconds(1);
        f = m.Snapshot();
        Assert.Empty(f.Trail);   // the trail is gone after 0.6 s
        Assert.Single(f.Ink);    // the ink is still there, fading
        Assert.InRange(f.Ink[0].Alpha, 0.5f, 0.95f);

        now += TimeSpan.FromSeconds(5);
        Assert.True(m.Snapshot().IsEmpty); // all of it gone
    }

    private sealed class Recorder : ILaserOverlay
    {
        public readonly List<LaserFrame> Frames = new();
        public void Show(LaserFrame frame) { lock (Frames) Frames.Add(frame); }
    }

    [Fact]
    public async Task The_receiver_draws_the_laser_and_leaves_the_mouse_and_the_agents_alone()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var agent = arbiter.Acquire("agent").Id;
        var overlay = new Recorder();
        using var sink = new GestureSink(arbiter, null, () => new RectPx(0, 0, 1920, 1080), person: true, overlay);
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Laser, 0.5, 0.5));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.InkDown, 0.5, 0.5));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Laser, 0.6, 0.5));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.InkUp, 0.6, 0.5));
        await Task.Delay(150);
        LaserFrame last;
        lock (overlay.Frames) { Assert.NotEmpty(overlay.Frames); last = overlay.Frames[^1]; }
        Assert.Equal(new PointPx(1151, 540), last.Dot);
        Assert.Single(last.Ink);
        Assert.Empty(backend.Events); // the real mouse never moved
        // The agents were not paused by the laser.
        var r = await arbiter.RunAsync(agent, new ClickGesture { X = 5, Y = 5 }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(r);
        // Turning it off clears the screen.
        await sink.OnEvent("mac", new GestureEvent(GestureKind.LaserOff, 0, 0));
        await Task.Delay(100);
        Assert.Null(sink.Laser.Snapshot().Dot);
    }
}

public class GlideTests
{
    private static List<int> Xs(FakeBackend b) => b.Events.Where(e => e.Contains(":move ")).Select(e => int.Parse(e.Split(' ')[1].Split(',')[0])).ToList();

    [Fact]
    public async Task The_pointer_glides_through_the_points_between_two_hand_positions()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        using var sink = new GestureSink(arbiter, null, () => new RectPx(0, 0, 1920, 1080), person: true);
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.1, 0.5));
        await Task.Delay(80);
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.5, 0.5));
        await Task.Delay(150);
        var xs = Xs(backend).Where(x => x > 192).ToList();
        Assert.Equal(960, xs[^1]);                                       // it gets there
        Assert.True(xs.Count(x => x < 960) >= 2, string.Join(" ", xs));  // through points on the way, not one jump
        for (var i = 1; i < xs.Count; i++) Assert.True(xs[i] >= xs[i - 1], string.Join(" ", xs));
    }

    [Fact]
    public async Task A_press_stops_the_glide_so_nothing_moves_while_the_button_is_down()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        using var sink = new GestureSink(arbiter, null, () => new RectPx(0, 0, 1920, 1080), person: true);
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.1, 0.5));
        await Task.Delay(80);
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.9, 0.5));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Down, 0.9, 0.5) { Button = MouseButton.Left });
        await Task.Delay(150);
        var events = backend.Events.ToList();
        var down = events.FindIndex(e => e.Contains(":down"));
        Assert.True(down >= 0);
        Assert.DoesNotContain(events.Skip(down + 1), e => e.Contains(":move ") && !e.EndsWith(" 1727,540"));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Up, 0.9, 0.5) { Button = MouseButton.Left });
    }
}
