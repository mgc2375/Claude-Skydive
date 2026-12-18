using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Tests;

namespace ClaudeSkydive.Gestures.Tests;

/// <summary>Synthetic hands in a 640x480 camera frame, in MediaPipe's 21-point layout.</summary>
internal static class Hands
{
    public static Hand Pose(string pose, float dx = 0, float dy = 0, DateTime? at = null)
    {
        var p = new Pt[21];
        Pt P(float x, float y) => new(x + dx, y + dy);
        p[0] = P(320, 420); // wrist
        // Knuckles (MCP): index, middle, ring, pinky.
        var mcp = new[] { (5, 275f, 300f), (9, 310f, 292f), (13, 343f, 298f), (17, 372f, 312f) };
        bool[] up = pose switch
        {
            "palm" => new[] { true, true, true, true },
            "fist" => new[] { false, false, false, false },
            "point" => new[] { true, false, false, false },
            "two" => new[] { true, true, false, false },
            "rock" => new[] { true, false, false, true },
            "relaxed" => new[] { true, true, false, false },
            "three" => new[] { true, true, true, false },
            "pinch-three" => new[] { true, true, false, false }, // thumb, index and middle together
            "pinch" => new[] { true, false, false, false },        // thumb to the raised index
            "pinch-middle" => new[] { false, true, false, false }, // thumb to the raised middle finger
            _ => new[] { true, true, false, false },
        };
        for (var f = 0; f < 4; f++)
        {
            var (i, x, y) = mcp[f];
            p[i] = P(x, y);
            if (up[f]) { p[i + 1] = P(x, y - 45); p[i + 2] = P(x, y - 75); p[i + 3] = P(x, y - 100); }
            else { p[i + 1] = P(x, y - 25); p[i + 2] = P(x, y - 5); p[i + 3] = P(x, y + 15); }
        }
        if (pose == "relaxed")
            foreach (var (i, x, y) in mcp.Skip(2)) { p[i + 1] = P(x, y - 35); p[i + 2] = P(x, y - 42); p[i + 3] = P(x, y - 45); }
        // Thumb: out to the side, folded across the palm, or touching the index / middle tip.
        p[1] = P(290, 395); p[2] = P(262, 370); p[3] = P(242, 350);
        p[4] = pose switch
        {
            "palm" => P(195, 322),
            "pinch" => new Pt(p[8].X + 4, p[8].Y + 4),
            "pinch-three" => new Pt((p[8].X + p[12].X) / 2 + 2, p[12].Y + 4),
            "pinch-middle" => new Pt(p[12].X + 4, p[12].Y + 4),
            _ => P(300, 345),
        };
        return new Hand(p, 0.99, at ?? DateTime.UtcNow);
    }
}

public class RecognizerTests
{
    private static List<GestureEvent> Run(GestureRecognizer r, IEnumerable<(string Pose, float Dx, float Dy, int Ms)> frames)
    {
        var t0 = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var all = new List<GestureEvent>();
        foreach (var (pose, dx, dy, ms) in frames)
            all.AddRange(r.Next(pose == "none" ? null : Hands.Pose(pose, dx, dy, t0.AddMilliseconds(ms)), 640, 480));
        return all;
    }

    private static IEnumerable<(string, float, float, int)> Hold(string pose, int fromMs, int toMs, float dx = 0, float dy = 0)
    {
        for (var ms = fromMs; ms <= toMs; ms += 33) yield return (pose, dx, dy, ms);
    }

    [Fact]
    public void Moving_the_hand_moves_the_pointer_the_mirrored_way()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("palm", 0, 200).Concat(Enumerable.Range(1, 20).Select(i => ("palm", -5f * i, 0f, 200 + i * 33))));
        var moves = e.Where(x => x.Kind == GestureKind.Move).ToList();
        Assert.True(moves.Count > 2, string.Join(", ", e.Select(x => x.Describe)));
        // The camera sees you mirrored: your hand moving to its left (your right) moves the pointer right.
        Assert.True(moves[^1].X > moves[0].X + 0.15, $"{moves[0].X} -> {moves[^1].X}");
    }

    [Fact]
    public void A_pinch_is_a_held_left_button_and_letting_go_releases_it()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("two", 0, 200).Concat(Hold("pinch", 233, 500, dx: -40)).Concat(Hold("two", 533, 700, dx: -40)));
        var down = e.FindIndex(x => x.Kind == GestureKind.Down);
        var up = e.FindIndex(x => x.Kind == GestureKind.Up);
        Assert.True(down >= 0 && up > down, string.Join(", ", e.Select(x => x.Describe)));
        Assert.Equal(MouseButton.Left, e[down].Button);
        Assert.Contains(e.Skip(down).Take(up - down), x => x.Kind == GestureKind.Move); // moved while held: a drag
        Assert.Single(e, x => x.Kind == GestureKind.Down); // no double click from a shaky pinch
    }

    [Fact]
    public void Thumb_and_middle_finger_is_a_right_click()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("two", 0, 100).Concat(Hold("pinch-middle", 133, 300)).Concat(Hold("two", 333, 400)));
        Assert.Contains(e, x => x.Kind == GestureKind.Down && x.Button == MouseButton.Right);
        Assert.Contains(e, x => x.Kind == GestureKind.Up && x.Button == MouseButton.Right);
        Assert.DoesNotContain(e, x => x.Button == MouseButton.Left && x.Kind == GestureKind.Down);
    }

    private static int Scrolled(IEnumerable<GestureEvent> e) => e.Where(x => x.Kind == GestureKind.Scroll).Sum(x => x.Notches);
    private static IEnumerable<(string, float, float, int)> Stroke(int from, int frames, float perFrame, float y0 = 0) =>
        Enumerable.Range(0, frames).Select(i => ("two", 0f, y0 + (i + 1) * perFrame, from + i * 33));

    [Fact]
    public void A_relaxed_hand_never_scrolls_however_it_moves()
    {
        var r = new GestureRecognizer();
        // Ring and little finger half curled, index and middle a bit straighter: the pose that used to scroll.
        var e = Run(r, Enumerable.Range(0, 90).Select(i => ("relaxed", 0f, (float)(40 * Math.Sin(i / 8.0)), i * 33)));
        Assert.DoesNotContain(e, x => x.Kind == GestureKind.Scroll);
        Assert.Contains(e, x => x.Kind == GestureKind.Move);
    }

    [Fact]
    public void Two_fingers_in_passing_do_not_scroll()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("palm", 0, 300).Concat(Stroke(333, 4, -10)).Concat(Hold("palm", 466, 700, dy: -40)));
        Assert.DoesNotContain(e, x => x.Kind == GestureKind.Scroll);
    }

    [Fact]
    public void A_comfortable_stroke_scrolls_a_long_way_and_a_quick_one_further()
    {
        // 144 pixels of a 480 high picture: just under a third of the camera's view.
        var slow = Scrolled(Run(new GestureRecognizer(), Hold("two", 0, 300).Concat(Stroke(333, 36, -4)).Concat(Hold("two", 1533, 1800, dy: -144))));
        var fast = Scrolled(Run(new GestureRecognizer(), Hold("two", 0, 300).Concat(Stroke(333, 8, -18)).Concat(Hold("two", 600, 900, dy: -144))));
        Assert.InRange(slow, 12, 20);
        Assert.InRange(fast, slow * 5 / 4, 45);
        var half = new GestureRecognizer();
        half.Apply(new HandProfile { ScrollSpeed = 0.5 });
        Assert.InRange(Scrolled(Run(half, Hold("two", 0, 300).Concat(Stroke(333, 36, -4)).Concat(Hold("two", 1533, 1800, dy: -144)))), slow / 2 - 2, slow / 2 + 2);
    }

    [Fact]
    public void A_shaky_scroll_goes_one_way_and_survives_a_bad_frame()
    {
        var r = new GestureRecognizer();
        var rnd = new Random(5);
        var frames = Hold("two", 0, 300).Concat(Enumerable.Range(0, 40).Select(i =>
            (i == 20 ? "palm" : "two", 0f, -3f * i + (float)(rnd.NextDouble() - 0.5) * 5, 333 + i * 33)));
        var n = Run(r, frames).Where(x => x.Kind == GestureKind.Scroll).Select(x => x.Notches).ToList();
        Assert.All(n, x => Assert.True(x > 0, string.Join(" ", n)));
        Assert.True(n.Sum() > 8, string.Join(" ", n));
        // Holding the pose still scrolls nothing.
        Assert.Equal(0, Scrolled(Run(new GestureRecognizer(), Enumerable.Range(0, 60).Select(i => ("two", 0f, (float)(rnd.NextDouble() - 0.5) * 5, i * 33)))));
    }

    [Fact]
    public void The_pointer_is_where_it_was_after_a_scroll()
    {
        var r = new GestureRecognizer();
        Run(r, Hold("two", 0, 300));
        var (x, y) = (r.LastX, r.LastY);
        Run(r, Stroke(333, 20, -6).Concat(Hold("palm", 1000, 1300, dy: -120)));
        Assert.Equal(x, r.LastX, 2);
        Assert.Equal(y, r.LastY, 2);
    }

    [Fact]
    public void Two_fingers_moving_up_scroll_up_without_moving_the_pointer()
    {
        var r = new GestureRecognizer();
        var frames = Enumerable.Range(0, 20).Select(i => ("two", 0f, -i * 6f, i * 33));
        var e = Run(r, frames);
        Assert.True(e.Where(x => x.Kind == GestureKind.Scroll).Sum(x => x.Notches) > 2, string.Join(", ", e.Select(x => x.Describe)));
        Assert.True(e.Count(x => x.Kind == GestureKind.Move) <= 1);
    }

    [Fact]
    public void An_open_palm_held_pauses_and_a_fist_held_stops_once_each()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("palm", 0, 1200).Concat(Hold("fist", 1233, 2500)));
        Assert.Single(e, x => x.Kind == GestureKind.Pause);
        Assert.Single(e, x => x.Kind == GestureKind.Stop);
        Assert.DoesNotContain(Run(new GestureRecognizer(), Hold("palm", 0, 300)), x => x.Kind == GestureKind.Pause); // a brief palm is not a pause
    }

    [Fact]
    public void Pointing_still_for_a_second_points_it_out()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("point", 0, 1300));
        Assert.Single(e, x => x.Kind == GestureKind.Point);
        var moving = Run(new GestureRecognizer(), Enumerable.Range(0, 40).Select(i => ("point", i * 5f, 0f, i * 33)));
        Assert.DoesNotContain(moving, x => x.Kind == GestureKind.Point);
    }

    [Fact]
    public void Losing_the_hand_lets_go_of_a_held_button()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("two", 0, 100).Concat(Hold("pinch", 133, 300)).Append(("none", 0f, 0f, 333)));
        Assert.Equal(GestureKind.Up, e[^2].Kind);
        Assert.Equal(GestureKind.Lost, e[^1].Kind);
    }

    [Fact]
    public void Moving_an_open_hand_around_is_never_a_pause_or_a_click()
    {
        // Two seconds of sweeping the pointer with an open palm, back and forth.
        var frames = Enumerable.Range(0, 60).Select(i => ("palm", (float)(80 * Math.Sin(i / 4.0)), (float)(30 * Math.Cos(i / 5.0)), i * 33));
        var e = Run(new GestureRecognizer(), frames);
        Assert.DoesNotContain(e, x => x.Kind is GestureKind.Pause or GestureKind.Stop or GestureKind.Down or GestureKind.Scroll);
        Assert.True(e.Count(x => x.Kind == GestureKind.Move) > 20);
    }

    [Fact]
    public void A_one_frame_pinch_flicker_does_not_click()
    {
        var e = Run(new GestureRecognizer(), Hold("two", 0, 200).Append(("pinch", 0f, 0f, 233)).Concat(Hold("two", 266, 400)));
        Assert.DoesNotContain(e, x => x.Kind == GestureKind.Down);
    }

    [Fact]
    public void Sweep_a_fast_flick_goes_further_than_the_same_slow_move()
    {
        var r = new GestureRecognizer();
        var (slowX, _) = r.SweepStep(0.1, 0, 1.0);   // a tenth of the box over a second
        var (fastX, _) = r.SweepStep(0.1, 0, 0.04);  // the same in one frame
        Assert.Equal(0.1 * r.SweepGainSlow, slowX, 6);
        Assert.True(fastX > 1.5 * slowX, $"{fastX}");
    }

    [Fact]
    public void Sweep_a_quick_move_that_stops_glides_in_without_passing_its_stop()
    {
        var r = new GestureRecognizer();
        var frames = new List<(string, float, float, int)>();
        for (var i = 0; i < 10; i++) frames.Add(("palm", 0, 0, i * 33));                   // settle
        for (var i = 0; i < 8; i++) frames.Add(("palm", (i + 1) * 12f, 0, 330 + i * 33));  // a quick move
        for (var i = 0; i < 20; i++) frames.Add(("palm", 96f, 0, 594 + (i + 1) * 33));    // then still
        var xs = Run(r, frames).Where(x => x.Kind == GestureKind.Move).Select(x => x.X).ToList();
        var rest = xs[^1];
        // One direction all the way (the camera is mirrored, so leftward), never past where it comes to rest.
        for (var i = 1; i < xs.Count; i++) Assert.True(xs[i] <= xs[i - 1] + 1e-6, $"turned back at {i}");
        Assert.True(xs.Min() >= rest - 1e-6, $"passed its stop: {xs.Min():0.000} < {rest:0.000}");
        // It comes to rest within a few frames of the hand: no moves trickle on after that.
        Assert.True(xs.Count <= 8 + 5, "still moving: " + string.Join(" ", xs.Select(x => x.ToString("0.000"))));
    }

    [Fact]
    public void Sweep_tracking_noise_on_a_still_hand_does_not_shake_the_pointer()
    {
        var r = new GestureRecognizer();
        var rnd = new Random(7);
        var e = Run(r, Enumerable.Range(0, 60).Select(i => ("palm", (float)(rnd.NextDouble() - 0.5) * 4, (float)(rnd.NextDouble() - 0.5) * 4, i * 33)))
            .Where(x => x.Kind == GestureKind.Move).Skip(10).Select(x => x.X).ToList();
        Assert.True(e.Count == 0 || e.Max() - e.Min() < 0.01, "shook: " + string.Join(" ", e.Select(x => x.ToString("0.000"))));
    }

    [Fact]
    public void Sweep_the_pointer_stays_put_when_the_hand_leaves_and_comes_back_elsewhere()
    {
        var r = new GestureRecognizer();
        var e = Run(r, Hold("palm", 0, 300).Concat(Hold("palm", 333, 700, dx: -60)));
        var before = e.Last(x => x.Kind == GestureKind.Move);
        // The hand leaves, then reappears far away: no jump to where it now is.
        var back = Run(r, new[] { ("none", 0f, 0f, 733) }.Concat(Hold("palm", 766, 1000, dx: 120)));
        var first = back.First(x => x.Kind == GestureKind.Move);
        Assert.Equal(before.X, first.X, 2);
        Assert.Equal(before.Y, first.Y, 2);
    }

    [Fact]
    public void Absolute_mode_still_maps_the_hand_straight_to_the_screen()
    {
        var a = Run(new GestureRecognizer { Sweep = false }, Hold("palm", 0, 300)).Last(x => x.Kind == GestureKind.Move);
        var b = Run(new GestureRecognizer { Sweep = false }, Hold("palm", 0, 300)).Last(x => x.Kind == GestureKind.Move);
        Assert.Equal(a.X, b.X, 6);
        Assert.InRange(a.X, 0, 1);
    }

    [Fact]
    public void The_one_euro_filter_steadies_jitter_and_follows_real_moves()
    {
        var f = new OneEuro();
        var t = DateTime.UtcNow;
        var rnd = new Random(3);
        var still = Enumerable.Range(0, 60).Select(i => f.Filter(0.5 + (rnd.NextDouble() - 0.5) * 0.01, t.AddMilliseconds(i * 33))).Skip(10).ToList();
        Assert.True(still.Max() - still.Min() < 0.006, $"jitter left: {still.Max() - still.Min():0.0000}");
        double last = 0;
        for (var i = 0; i < 15; i++) last = f.Filter(0.9, t.AddMilliseconds(2000 + i * 33));
        Assert.True(last > 0.85, $"lagged: {last:0.000}");
    }
}

public class LinkTests
{
    private static (Stream A, Stream B) Pipe()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var c = new TcpClient();
        c.Connect(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var s = l.AcceptTcpClient();
        l.Stop();
        return (c.GetStream(), s.GetStream());
    }

    [Fact]
    public void Pairing_codes_are_easy_to_type_and_normalised()
    {
        var code = GestureLink.NewCode();
        Assert.Matches("^[A-Z2-9]{5}-[A-Z2-9]{5}$", code);
        Assert.DoesNotContain('O', code); Assert.DoesNotContain('0', code); Assert.DoesNotContain('I', code); Assert.DoesNotContain('1', code);
        Assert.Equal(GestureLink.KeyFrom(code), GestureLink.KeyFrom(code.ToLowerInvariant().Replace("-", " ")));
    }

    [Fact]
    public async Task Gestures_travel_encrypted_and_arrive_in_order()
    {
        var (a, b) = Pipe();
        var key = GestureLink.KeyFrom("ABCDE-FGHJK");
        var accept = GestureLink.AcceptAsync(b, key, default);
        var sender = await GestureLink.ConnectAsync(a, key, "mac", default);
        var (receiver, device) = await accept;
        Assert.Equal("mac", device);
        var sent = new[] { new GestureEvent(GestureKind.Move, 0.25, 0.75, Seq: 1), new GestureEvent(GestureKind.Down, 0.25, 0.75, MouseButton.Left, Seq: 2) };
        await sender.SendAsync(GestureLink.ToMessage(sent), default);
        var got = GestureLink.FromMessage((await receiver.ReceiveAsync(default))!).ToList();
        Assert.Equal(sent.Select(x => x.Describe), got.Select(x => x.Describe));
    }

    [Fact]
    public async Task A_wrong_pairing_code_is_refused_on_both_sides()
    {
        var (a, b) = Pipe();
        var accept = GestureLink.AcceptAsync(b, GestureLink.KeyFrom("ABCDE-FGHJK"), default);
        var ex = await Assert.ThrowsAsync<CryptographicException>(() => GestureLink.ConnectAsync(a, GestureLink.KeyFrom("WRONG-CODE2"), "mac", default));
        Assert.Contains("pairing code", ex.Message);
        a.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => accept);
    }

    [Fact]
    public async Task A_replayed_message_ends_the_link()
    {
        // Copy everything the sender writes, then send its gesture frame a second time (a replay).
        var key = GestureLink.KeyFrom("ABCDE-FGHJK");
        var (a, b) = Pipe();
        var copy = new MemoryStream();
        var accept = GestureLink.AcceptAsync(b, key, default);
        var sender = await GestureLink.ConnectAsync(new Duplex(a, new Tee(copy, a)), key, "mac", default);
        var (receiver, _) = await accept;
        await sender.SendAsync(GestureLink.ToMessage(new[] { new GestureEvent(GestureKind.Move, 0.5, 0.5, Seq: 1) }), default);
        Assert.NotNull(await receiver.ReceiveAsync(default));
        var wire = copy.ToArray();
        await a.WriteAsync(wire.AsMemory(FrameStart(wire, 1))); // frame 0 was the hello, frame 1 the gesture
        await Assert.ThrowsAsync<CryptographicException>(() => receiver.ReceiveAsync(default));
    }

    private static int FrameStart(byte[] wire, int index)
    {
        var at = 0;
        for (var i = 0; i < index; i++) at += 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(at));
        return at;
    }

    [Fact]
    public void A_flipped_byte_fails_authentication()
    {
        var key = GestureLink.KeyFrom("ABCDE-FGHJK");
        using var aes = new AesGcm(key, 16);
        var nonce = new byte[12]; var plain = "{\"t\":\"g\"}"u8.ToArray(); var cipher = new byte[plain.Length]; var tag = new byte[16];
        aes.Encrypt(nonce, plain, cipher, tag);
        cipher[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => aes.Decrypt(nonce, cipher, tag, new byte[plain.Length]));
    }

    /// <summary>Reads from one stream, writes to the real one and a copy.</summary>
    private sealed class Duplex : Stream
    {
        private readonly Stream _read, _write;
        public Duplex(Stream read, Stream write) { _read = read; _write = write; }
        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _read.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _write.WriteAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => _write.FlushAsync(ct);
        public override void Flush() => _write.Flush();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set { } }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }

    private sealed class Tee : Stream
    {
        private readonly MemoryStream _copy;
        private readonly Stream _real;
        public Tee(MemoryStream copy, Stream real) { _copy = copy; _real = real; }
        public override void Write(byte[] buffer, int offset, int count) { _copy.Write(buffer, offset, count); _real.Write(buffer, offset, count); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { _copy.Write(buffer.Span); await _real.WriteAsync(buffer, ct); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => _real.Flush();
        public override Task FlushAsync(CancellationToken ct) => _real.FlushAsync(ct);
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => _copy.Length; public override long Position { get => 0; set { } }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }
}
