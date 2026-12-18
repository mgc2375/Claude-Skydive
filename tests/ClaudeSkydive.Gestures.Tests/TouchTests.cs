using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Tests;

namespace ClaudeSkydive.Gestures.Tests;

/// <summary>Laser mode: a pinch is a finger on glass.</summary>
public class TouchTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Person
    {
        public readonly GestureRecognizer R = new() { Laser = true };
        public readonly List<GestureEvent> All = new();
        private int _ms;
        private float _x, _y;
        private readonly Random _rnd = new(3);
        public void Show(string pose, int frames, float vx = 0, float vy = 0)
        {
            for (var i = 0; i < frames; i++)
            {
                _x += vx; _y += vy;
                var h = Hands.Pose(pose, _x, _y, T0.AddMilliseconds(_ms += 33));
                h = h with { Points = h.Points.Select(p => new Pt(p.X + (float)_rnd.NextDouble(), p.Y + (float)_rnd.NextDouble())).ToArray() };
                All.AddRange(R.Next(h, 640, 480));
            }
        }
        public void Leave() => All.AddRange(R.Next(null, 640, 480));
        public List<GestureKind> Kinds => All.Where(e => e.Kind is not (GestureKind.Laser or GestureKind.Move or GestureKind.Pan or GestureKind.Touch)).Select(e => e.Kind).ToList();
        public IEnumerable<GestureEvent> Of(GestureKind k) => All.Where(e => e.Kind == k);
    }

    private static Person Pointing() { var p = new Person(); p.Show("point", 15); return p; }

    [Fact]
    public void A_quick_pinch_taps_where_it_pointed()
    {
        var p = Pointing();
        var (x, y) = (p.R.LastX, p.R.LastY);
        p.Show("pinch", 6); p.Show("point", 10);
        Assert.Equal(new[] { GestureKind.Down, GestureKind.Up }, p.Kinds);
        var d = p.Of(GestureKind.Down).Single();
Assert.Equal(MouseButton.Left, d.Button);
        Assert.InRange(Math.Abs(d.X - x) + Math.Abs(d.Y - y), 0, 0.03);
        Assert.Equal(new[] { 1, 0 }, p.Of(GestureKind.Touch).Select(e => e.Notches));
        Assert.Empty(p.Of(GestureKind.Pan));
    }

    [Fact]
    public void Two_quick_taps_land_on_the_same_spot_so_they_double_click()
    {
        var p = Pointing();
        p.Show("pinch", 5); p.Show("point", 5, 1, 1); p.Show("pinch", 5); p.Show("point", 5);
        var d = p.Of(GestureKind.Down).ToList();
        Assert.Equal(2, d.Count);
        Assert.Equal((d[0].X, d[0].Y), (d[1].X, d[1].Y));
    }

    [Fact]
    public void Pinch_and_move_pushes_the_page_exactly_as_far_as_the_finger_goes()
    {
        var p = Pointing();
        p.Show("pinch", 4); p.Show("pinch", 20, 0, -5); p.Show("pinch", 12); p.Show("point", 10);
        Assert.Equal(new[] { GestureKind.PanEnd }, p.Kinds); // no click, no drag
        // 100 of the 288 pixel box, up: the page goes up with it. Less the wobble allowance.
        Assert.InRange(p.Of(GestureKind.Pan).Sum(e => e.DY), -100 / 288.0, -100 / 288.0 + 0.03);
        Assert.Equal(0, p.Of(GestureKind.Pan).Sum(e => Math.Abs(e.DX))); // straight up means straight up
        var end = p.Of(GestureKind.PanEnd).Single();
        Assert.Equal((0, 0), (end.DX, end.DY)); // it had stopped before letting go: no glide
        // The mouse stayed where the page was touched.
        var from = p.All.FindIndex(e => e.Kind == GestureKind.Touch);
        var to = p.All.FindIndex(e => e.Kind == GestureKind.PanEnd);
        Assert.DoesNotContain(p.All.Skip(from).Take(to - from), e => e.Kind == GestureKind.Move);
        Assert.Contains(p.All.Skip(from).Take(to - from), e => e.Kind == GestureKind.Laser); // the dot goes with the finger
    }

    [Fact]
    public void A_flick_glides_on()
    {
        var p = Pointing();
        p.Show("pinch", 3); p.Show("pinch", 6, 0, 14); p.Show("point", 5);
        var end = p.Of(GestureKind.PanEnd).Single();
        Assert.InRange(end.DY, 1.0, 2.0); // 14 of 288 pixels every 33 ms is 1.5 screens a second
        Assert.Equal(0, end.DX);
    }

    [Fact]
    public void Held_still_first_it_picks_up_and_drags()
    {
        var p = Pointing();
        p.Show("pinch", 20); p.Show("pinch", 15, -4, 0); p.Show("pinch", 3); p.Show("point", 8);
        Assert.Equal(new[] { GestureKind.Down, GestureKind.Up }, p.Kinds);
        var (d, u) = (p.Of(GestureKind.Down).Single(), p.Of(GestureKind.Up).Single());
        Assert.InRange(u.X - d.X, 0.12, 0.16); // 60 of 384 pixels, mirrored
        Assert.InRange(u.Y - d.Y, -0.02, 0.02);
        Assert.Equal(new[] { 1, 2, 0 }, p.Of(GestureKind.Touch).Select(e => e.Notches));
        Assert.Empty(p.Of(GestureKind.Pan));
        var a = p.All.IndexOf(d); var b = p.All.IndexOf(u);
        Assert.Contains(p.All.Skip(a).Take(b - a), e => e.Kind == GestureKind.Move); // the mouse goes along
    }

    [Fact]
    public void Held_still_and_let_go_is_a_long_press()
    {
        var p = Pointing();
        p.Show("pinch", 22); p.Show("point", 8);
        Assert.Equal(new[] { GestureKind.Down, GestureKind.Up }, p.Kinds);
        Assert.All(p.All.Where(e => e.Kind is GestureKind.Down or GestureKind.Up), e => Assert.Equal(MouseButton.Right, e.Button));
    }

    [Fact]
    public void Losing_the_hand_never_clicks_and_never_leaves_anything_held()
    {
        var p = Pointing();
        p.Show("pinch", 5); p.Leave();
        Assert.DoesNotContain(p.All, e => e.Kind == GestureKind.Down);
        p.Show("point", 10); p.Show("pinch", 20); p.Show("pinch", 10, -5, 0); p.Leave();
        Assert.Single(p.Of(GestureKind.Down));
        Assert.Single(p.Of(GestureKind.Up));
        p.Show("point", 10); p.Show("pinch", 3); p.Show("pinch", 8, 0, 12); p.Leave();
        var end = p.Of(GestureKind.PanEnd).Single();
        Assert.Equal((0, 0), (end.DX, end.DY));
    }

    [Fact]
    public void Pushes_cross_the_link_and_old_messages_still_read()
    {
        var sent = new[] { new GestureEvent(GestureKind.Pan, 0.5, 0.25, DX: -0.01, DY: 0.125), new GestureEvent(GestureKind.Move, 0.1, 0.2) };
        var m = GestureLink.ToMessage(sent);
        Assert.Equal(6, m["e"]![1]!.AsArray().Count); // others are as before, for a PC that is not updated yet
        Assert.Equal(sent, GestureLink.FromMessage(System.Text.Json.Nodes.JsonNode.Parse(m.ToJsonString())!).ToArray());
    }

    [Fact]
    public void The_page_follows_smoothly_then_glides_to_rest_and_stops_at_a_touch()
    {
        var s = new PanScroller();
        s.Push(0, 100);
        var steps = Enumerable.Range(0, 30).Select(_ => s.Step(0.008).Y).ToList();
        Assert.InRange(steps.Sum(), 99, 100);
        Assert.True(steps.Max() < 45); // spread out, not one jump
        Assert.True(s.Idle);

        s.Push(0, -10); s.Fling(0, -1000);
        var glide = new List<int>();
        for (var i = 0; i < 1000 && !s.Idle; i++) glide.Add(s.Step(0.008).Y);
        Assert.True(s.Idle);
        Assert.InRange(glide.Sum(), -470, -420); // speed times glide, and then some
        Assert.True(glide[5] < glide[100] && glide[100] < 0); // slowing down
        Assert.InRange(glide.Count * 0.008, 1, 2.5);

        s.Fling(0, 5000); s.Step(0.008); s.Stop();
        Assert.True(s.Idle);
        Assert.Equal((0, 0), s.Step(0.008));
    }

    [Fact]
    public async Task The_receiver_scrolls_under_the_finger_and_a_touch_stops_the_glide()
    {
        var backend = new FakeBackend(); // whole notches only, of 100 pixels
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        using var sink = new GestureSink(arbiter, null, () => new RectPx(0, 0, 1920, 1080), person: true);
        int Scrolled() => backend.Events.Where(e => e.Contains(":wheel ")).Sum(e => int.Parse(e.Split(' ')[1].Split(',')[0]));
        for (var i = 0; i < 10; i++) await sink.OnEvent("mac", new GestureEvent(GestureKind.Pan, 0.5, 0.5, DY: 0.05));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.PanEnd, 0.5, 0.5));
        for (var i = 0; i < 100 && Scrolled() < 5; i++) await Task.Delay(10);
        Assert.Equal(5, Scrolled()); // 540 pixels

        await sink.OnEvent("mac", new GestureEvent(GestureKind.PanEnd, 0.5, 0.5, DY: 3));
        for (var i = 0; i < 100 && Scrolled() < 7; i++) await Task.Delay(10);
        // Pointing elsewhere does not disturb the gliding page; touching it does.
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.1, 0.1));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Touch, 0.1, 0.1, Notches: 1));
        await Task.Delay(100);
        var stopped = Scrolled();
        Assert.True(stopped < 15, $"{stopped}"); // unstopped it goes 14 notches further
        await Task.Delay(200);
        Assert.Equal(stopped, Scrolled());
        Assert.Contains(backend.Events, e => e.EndsWith(":move 192,108")); // and the mouse went to the finger
    }
}
