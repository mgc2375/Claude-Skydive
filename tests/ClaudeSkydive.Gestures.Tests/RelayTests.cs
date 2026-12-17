using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Tests;

namespace ClaudeSkydive.Gestures.Tests;

/// <summary>Through the real Worker (relay/), where one is running: GESTURE_RELAY=ws://127.0.0.1:8787 (npx wrangler dev).</summary>
public class RelayTests
{
    private static string? Relay => Environment.GetEnvironmentVariable("GESTURE_RELAY");

    [Fact]
    public void A_room_name_does_not_give_the_pairing_code_away_and_is_stable()
    {
        var a = GestureRelay.RoomFor("ABCDE-FGHJK");
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.Equal(a, GestureRelay.RoomFor("abcde fghjk"));
        Assert.NotEqual(a, GestureRelay.RoomFor("ABCDE-FGHJL"));
        Assert.DoesNotContain("abcde", a);
        Assert.Equal($"wss://r.example.dev/room/{a}?role=sender&token=t%20k", GestureRelay.RoomUri("wss://r.example.dev/", "ABCDE-FGHJK", "sender", "t k").AbsoluteUri);
    }

    private static async Task Until(Func<bool> done, int ms = 5000)
    {
        for (var i = 0; i < ms / 20 && !done(); i++) await Task.Delay(20);
    }

    [Fact]
    public async Task Gestures_go_from_the_mac_to_the_pc_through_the_worker()
    {
        if (Relay is null) return;
        var code = GestureLink.NewCode();
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var eyes = new PerceptionHub();
        var settings = new GestureSettings { Code = code, Listen = "off", Relay = Relay, Monitor = -1 };
        using var receiver = new GestureReceiver(arbiter, eyes, () => new List<RectPx> { new(0, 0, 1920, 1080) }, settings);
        receiver.Start();
        await Task.Delay(800); // the PC joins the room first

        using var sender = new GestureSender(Relay, 0, code, "mac via relay");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Move, 0.5, 0.5, Seq: 1) }, default);
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5, Seq: 2), new GestureEvent(GestureKind.Up, 0.5, 0.5, Seq: 3) }, default);
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Point, 0.25, 0.25, Seq: 4) }, default);
        await Until(() => backend.Events.Any(e => e.Contains("up Left")) && eyes.EventsAfter(0).Any(e => e.Kind == PerceptionEvent.Pointing));
        Assert.Contains(backend.Events, e => e.Contains("move 960,540"));
        Assert.Contains(backend.Events, e => e.Contains("up Left"));
        Assert.Contains(eyes.EventsAfter(0), e => e.Kind == PerceptionEvent.Pointing);
        Assert.Contains("through the relay", sender.Status);

        // Round trips once connected: a move each way of the relay, several times.
        var times = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var before = backend.Events.Count;
            var t = System.Diagnostics.Stopwatch.StartNew();
            await sender.SendAsync(new[] { new GestureEvent(GestureKind.Move, 0.1 + i * 0.05, 0.3, Seq: 10 + i) }, default);
            await Until(() => backend.Events.Count > before, 2000);
            times.Add(t.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"relay: connected + first gestures in {sw.ElapsedMilliseconds} ms; a move arrives in {times.OrderBy(x => x).ElementAt(5):0} ms (median, local Worker)");
    }

    [Fact]
    public async Task A_wrong_code_reaches_nothing_and_a_sender_without_a_receiver_says_so()
    {
        if (Relay is null) return;
        var code = GestureLink.NewCode();
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend);
        using var receiver = new GestureReceiver(arbiter, null, () => new List<RectPx> { new(0, 0, 1920, 1080) },
            new GestureSettings { Code = code, Listen = "off", Relay = Relay });
        receiver.Start();
        await Task.Delay(800);
        // A wrong code is a different room: nobody is there.
        using var wrong = new GestureSender(Relay, 0, "WRONG-CODE2", "intruder");
        await wrong.SendAsync(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5, Seq: 1) }, default);
        Assert.Contains("not connected to the relay", wrong.Status);
        Assert.Empty(backend.Events);
    }
}
