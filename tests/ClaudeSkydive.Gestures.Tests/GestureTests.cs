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
        // Thumb: out to the side, folded across the palm, or touching the index / middle tip.
        p[1] = P(290, 395); p[2] = P(262, 370); p[3] = P(242, 350);
        p[4] = pose switch
        {
            "palm" => P(195, 322),
            "pinch" => new Pt(p[8].X + 4, p[8].Y + 4),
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
        var e = Run(r, Hold("palm", 0, 200).Concat(Hold("palm", 233, 900, dx: -100)));
        var moves = e.Where(x => x.Kind == GestureKind.Move).ToList();
        Assert.True(moves.Count > 2);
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
        Assert.DoesNotContain(Run(new GestureRecognizer(), Hold("palm", 0, 500)), x => x.Kind == GestureKind.Pause); // a brief palm is not a pause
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
