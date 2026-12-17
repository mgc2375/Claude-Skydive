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
    public void The_rock_sign_turns_the_laser_on_and_the_fingertip_becomes_the_laser()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("rock", 0, 1000).Concat(Hold("point", 1033, 1200)).Concat(Hold("point", 1233, 1500, dx: -60)));
        Assert.True(r.Laser);
        Assert.Contains(e, x => x.Kind == GestureKind.Laser);
        Assert.DoesNotContain(e, x => x.Kind is GestureKind.Move or GestureKind.Down); // no mouse at all
        var laser = e.Where(x => x.Kind == GestureKind.Laser).ToList();
        Assert.True(laser[^1].X > laser[0].X); // follows the (mirrored) fingertip
        // And the rock sign again turns it off.
        var off = Run(r, Hold("rock", 1533, 2600));
        Assert.False(r.Laser);
        Assert.Contains(off, x => x.Kind == GestureKind.LaserOff);
    }

    [Fact]
    public void A_pinch_in_laser_mode_draws_ink_and_never_clicks()
    {
        var r = new GestureRecognizer { Laser = true };
        var e = Run(r, Hold("point", 0, 200).Concat(Hold("pinch", 233, 600, dx: -40)).Concat(Hold("point", 633, 800, dx: -40)));
        Assert.Single(e, x => x.Kind == GestureKind.InkDown);
        Assert.Single(e, x => x.Kind == GestureKind.InkUp);
        Assert.DoesNotContain(e, x => x.Kind is GestureKind.Down or GestureKind.Up);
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
