using System.Net;
using System.Net.Sockets;
using System.Text;
using ClaudeSkydive.Gestures;

namespace ClaudeSkydive.Gestures.Tests;

public class LookAndPinchTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static GestureEvent Move(double x, double y) => new(GestureKind.Move, x, y);
    private static Gaze At(double u, double v, DateTime t) => new(u, v, true, t);

    [Fact]
    public void The_head_aims_and_the_hand_only_nudges()
    {
        var l = new LookAndPinch();
        // Hand in the middle of its box, looking at the top-left area: the pointer goes where you look.
        var e = l.Map(new[] { Move(0.5, 0.5) }, 0.5, 0.5, At(0.2, 0.3, T0), T0);
        Assert.Equal(0.2, e[0].X, 3);
        Assert.Equal(0.3, e[0].Y, 3);
        // The hand moves a fifth of its box right: the pointer moves a fraction of that (fine-tuning).
        e = l.Map(new[] { Move(0.7, 0.5) }, 0.7, 0.5, At(0.2, 0.3, T0.AddMilliseconds(33)), T0.AddMilliseconds(33));
        Assert.Equal(0.2 + 0.2 * l.FineGain, e[0].X, 3);
    }

    [Fact]
    public void Head_tremor_inside_the_fixation_radius_does_not_shake_the_pointer()
    {
        var l = new LookAndPinch();
        l.Map(new[] { Move(0.5, 0.5) }, 0.5, 0.5, At(0.5, 0.5, T0), T0);
        var e = l.Map(Array.Empty<GestureEvent>(), 0.5, 0.5, At(0.505, 0.497, T0.AddMilliseconds(16)), T0.AddMilliseconds(16));
        Assert.Empty(e);
        Assert.Equal((0.5, 0.5), l.Pointer);
    }

    [Fact]
    public void Turning_the_head_moves_the_pointer_even_with_the_hand_still()
    {
        var l = new LookAndPinch();
        l.Map(new[] { Move(0.5, 0.5) }, 0.5, 0.5, At(0.3, 0.5, T0), T0);
        var e = l.Map(Array.Empty<GestureEvent>(), 0.5, 0.5, At(0.7, 0.5, T0.AddMilliseconds(100)), T0.AddMilliseconds(100));
        var m = Assert.Single(e);
        Assert.Equal(GestureKind.Move, m.Kind);
        Assert.Equal(0.7, m.X, 3); // a saccade re-zeros the hand offset
    }

    [Fact]
    public void Looking_around_with_no_hand_in_view_sends_nothing()
    {
        var l = new LookAndPinch();
        var e = l.Map(Array.Empty<GestureEvent>(), -1, -1, At(0.4, 0.4, T0), T0);
        Assert.Empty(e);
    }

    [Fact]
    public void A_pinch_lands_where_you_look_and_the_drag_ignores_the_head()
    {
        var l = new LookAndPinch();
        l.Map(new[] { Move(0.5, 0.5) }, 0.5, 0.5, At(0.25, 0.25, T0), T0);
        var down = l.Map(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5) }, 0.5, 0.5, At(0.25, 0.25, T0.AddMilliseconds(33)), T0.AddMilliseconds(33));
        Assert.Equal(0.25, down[0].X, 3);
        // The head swings away while dragging; the drag follows the hand alone.
        var drag = l.Map(new[] { Move(0.6, 0.5) }, 0.6, 0.5, At(0.9, 0.9, T0.AddMilliseconds(66)), T0.AddMilliseconds(66));
        Assert.Equal(0.25 + 0.1 * l.DragGain, drag[0].X, 3);
        Assert.Equal(0.25, drag[0].Y, 3);
        var up = l.Map(new[] { new GestureEvent(GestureKind.Up, 0.6, 0.5) }, 0.6, 0.5, At(0.9, 0.9, T0.AddMilliseconds(99)), T0.AddMilliseconds(99));
        Assert.Equal(GestureKind.Up, up[0].Kind);
        Assert.Equal(drag[0].X, up[0].X, 6);
    }

    [Fact]
    public void Losing_the_hand_still_releases_at_the_last_point()
    {
        var l = new LookAndPinch();
        l.Map(new[] { Move(0.5, 0.5) }, 0.5, 0.5, At(0.4, 0.6, T0), T0);
        l.Map(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5) }, 0.5, 0.5, At(0.4, 0.6, T0), T0);
        var e = l.Map(new[] { new GestureEvent(GestureKind.Up, 0.5, 0.5), new GestureEvent(GestureKind.Lost, 0.5, 0.5) }, -1, -1, null, T0.AddMilliseconds(33));
        Assert.Equal(new[] { GestureKind.Up, GestureKind.Lost }, e.Select(x => x.Kind));
        Assert.All(e, x => { Assert.Equal(0.4, x.X, 3); Assert.Equal(0.6, x.Y, 3); });
    }

    [Fact]
    public void Without_fresh_gaze_it_is_the_plain_hand_mapping()
    {
        var l = new LookAndPinch();
        var e = l.Map(new[] { Move(0.8, 0.1) }, 0.8, 0.1, At(0.2, 0.2, T0), T0.AddSeconds(1)); // stale
        Assert.Equal((0.8, 0.1), (e[0].X, e[0].Y));
        Assert.Equal(AimState.HandOnly, l.State);
        e = l.Map(new[] { Move(0.3, 0.3) }, 0.3, 0.3, new Gaze(0.5, 0.5, false, T0), T0); // looking off the screen
        Assert.Equal((0.3, 0.3), (e[0].X, e[0].Y));
    }

    [Fact]
    public void The_whole_pipeline_from_a_real_recognizer_keeps_its_safety_events()
    {
        var r = new GestureRecognizer();
        var l = new LookAndPinch();
        var all = new List<GestureEvent>();
        for (var ms = 0; ms <= 600; ms += 33)
        {
            var pose = ms < 200 ? "point" : "pinch";
            var ev = r.Next(Hands.Pose(pose, 0, 0, T0.AddMilliseconds(ms)), 640, 480);
            all.AddRange(l.Map(ev, r.LastX, r.LastY, At(0.6, 0.4, T0.AddMilliseconds(ms)), T0.AddMilliseconds(ms)));
        }
        all.AddRange(l.Map(r.Next(null, 640, 480), -1, -1, null, T0.AddMilliseconds(700)));
        var down = Assert.Single(all, x => x.Kind == GestureKind.Down);
        Assert.Single(all, x => x.Kind == GestureKind.Up);
        Assert.Contains(all, x => x.Kind == GestureKind.Lost);
        Assert.InRange(down.X, 0.5, 0.7); // aimed by the head, not the hand
    }

    [Fact]
    public void Gaze_datagrams_parse_and_bad_ones_are_ignored()
    {
        Assert.Equal((7L, 0.25, 0.5, true), GazeLink.Parse("G 7 0.25 0.5 1"u8));
        Assert.False(GazeLink.Parse("G 8 0.25 0.5 0"u8)!.Value.On);
        Assert.Null(GazeLink.Parse("G x 0.1 0.1 1"u8));
        Assert.Null(GazeLink.Parse("G 9 NaN 0.1 1"u8));
        Assert.Null(GazeLink.Parse("hello"u8));
    }

    [Fact]
    public async Task The_link_takes_gaze_from_loopback_and_sends_the_aim_back()
    {
        using var aimIn = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var aimPort = ((IPEndPoint)aimIn.Client.LocalEndPoint!).Port;
        using var link = new GazeLink(0, aimPort);
        using var glasses = new UdpClient(AddressFamily.InterNetwork);
        var to = new IPEndPoint(IPAddress.Loopback, link.Port);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (link.Latest is null && DateTime.UtcNow < deadline)
        {
            var b = Encoding.ASCII.GetBytes("G 1 0.3 0.7 1");
            await glasses.SendAsync(b, b.Length, to);
            await Task.Delay(20);
        }
        Assert.NotNull(link.Latest);
        Assert.Equal(0.3, link.Latest!.Value.U, 6);
        Assert.True(link.Latest.Value.OnScreen);

        link.SendAim(0.31, 0.69, AimState.Held);
        var got = await aimIn.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("A 0.31000 0.69000 1", Encoding.ASCII.GetString(got.Buffer));
    }
}
