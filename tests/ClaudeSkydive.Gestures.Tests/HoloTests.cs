using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;

namespace ClaudeSkydive.Gestures.Tests;

public class HoloGestureTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private static List<HoloGesture> Run(HoloGestures g, IEnumerable<Hand[]> frames)
    {
        var all = new List<HoloGesture>();
        foreach (var f in frames) all.AddRange(g.Next(f, 640, 480));
        return all;
    }

    private static IEnumerable<Hand[]> Frames(int from, int to, Func<int, Hand[]> at)
    {
        for (var ms = from; ms <= to; ms += 33) yield return at(ms);
    }

    [Fact]
    public void One_hand_pinch_and_move_turns_the_model()
    {
        var g = new HoloGestures();
        var e = Run(g, Frames(0, 100, ms => new[] { Hands.Pose("point", 0, 0, T0.AddMilliseconds(ms)) })
            .Concat(Frames(133, 700, ms => new[] { Hands.Pose("pinch", -(ms - 133) / 4f, 0, T0.AddMilliseconds(ms)) })));
        var turns = e.Where(x => x.Kind == "rotate").ToList();
        Assert.NotEmpty(turns);
        Assert.True(turns.Sum(t => t.A) > 0.2); // the hand moved left in the image = right to you (mirrored): positive yaw
        Assert.DoesNotContain(e, x => x.Kind is "scale" or "tap");
    }

    [Fact]
    public void A_quick_pinch_that_does_not_move_is_a_tap()
    {
        var g = new HoloGestures();
        var e = Run(g, Frames(0, 100, ms => new[] { Hands.Pose("point", 0, 0, T0.AddMilliseconds(ms)) })
            .Concat(Frames(133, 266, ms => new[] { Hands.Pose("pinch", 0, 0, T0.AddMilliseconds(ms)) }))
            .Concat(Frames(299, 400, ms => new[] { Hands.Pose("point", 0, 0, T0.AddMilliseconds(ms)) })));
        Assert.Single(e, x => x.Kind == "tap");
    }

    [Fact]
    public void Two_hands_pinched_and_pulled_apart_scale_it_up()
    {
        var g = new HoloGestures();
        Hand[] Pair(int ms, float spread) => new[]
        {
            Hands.Pose("pinch", -spread, 0, T0.AddMilliseconds(ms)),
            Hands.Pose("pinch", spread, 0, T0.AddMilliseconds(ms)),
        };
        var e = Run(g, Frames(0, 600, ms => Pair(ms, 100 + ms / 10f)));
        var scale = e.Where(x => x.Kind == "scale").Aggregate(1.0, (f, x) => f * x.A);
        Assert.True(scale > 1.3, $"scale {scale}");
        Assert.DoesNotContain(e, x => x.Kind is "rotate" or "tap");
    }

    [Fact]
    public void Two_hands_turned_like_a_wheel_twist_it()
    {
        var g = new HoloGestures();
        Hand[] Pair(int ms)
        {
            var lift = ms / 8f; // the right hand rises, the left falls
            return new[] { Hands.Pose("pinch", -130, lift, T0.AddMilliseconds(ms)), Hands.Pose("pinch", 130, -lift, T0.AddMilliseconds(ms)) };
        }
        var e = Run(g, Frames(0, 500, Pair));
        Assert.True(Math.Abs(e.Where(x => x.Kind == "twist").Sum(x => x.A)) > 0.2);
    }

    [Fact]
    public void Two_fingers_up_slide_the_section_plane()
    {
        var g = new HoloGestures();
        var e = Run(g, Frames(0, 500, ms => new[] { Hands.Pose("two", 0, -ms / 6f, T0.AddMilliseconds(ms)) }));
        Assert.True(e.Where(x => x.Kind == "section").Sum(x => x.A) > 0.1); // hand raised: the cut rises
    }

    [Fact]
    public void Both_hands_two_fingers_up_held_switch_modes_once()
    {
        var g = new HoloGestures();
        var e = Run(g, Frames(0, 2000, ms => new[] { Hands.Pose("two", -150, 0, T0.AddMilliseconds(ms)), Hands.Pose("two", 150, 0, T0.AddMilliseconds(ms)) }));
        Assert.Single(e, x => x.Kind == "toggle");
    }

    [Fact]
    public void The_batch_message_is_compact_json()
    {
        var m = HoloGestures.ToMessage(new[] { new HoloGesture("rotate", 0.1234567, -0.5), new HoloGesture("tap") });
        Assert.Equal("""{"t":"holo-g","e":[["rotate",0.123457,-0.5],["tap",0,0]]}""", m.ToJsonString());
    }
}

public class HoloLinkTests
{
    private static async Task<JsonNode?> Line(StreamReader r) => await r.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) is { } l ? JsonNode.Parse(l) : null;

    [Fact]
    public async Task The_model_comes_from_Revit_to_the_Mac_and_picks_go_back()
    {
        var dir = Directory.CreateTempSubdirectory("holo");
        var revitJson = Path.Combine(dir.FullName, "revit.json");
        // A stand-in for the Revit add-in: loopback, secret first, then newline JSON.
        var revit = new TcpListener(IPAddress.Loopback, 0);
        revit.Start();
        File.WriteAllText(revitJson, $$"""{"port":{{((IPEndPoint)revit.LocalEndpoint).Port}},"secret":"s3cret","pid":1}""");
        var fromMac = new List<JsonNode>();
        var revitTask = Task.Run(async () =>
        {
            using var tcp = await revit.AcceptTcpClientAsync();
            var s = tcp.GetStream();
            var r = new StreamReader(s);
            var w = new StreamWriter(s) { NewLine = "\n", AutoFlush = true };
            var auth = await Line(r);
            Assert.Equal("s3cret", auth!["secret"]!.GetValue<string>());
            var on = await Line(r);
            lock (fromMac) fromMac.Add(on!);
            await w.WriteLineAsync("""{"t":"holo-begin","rev":1,"doc":"Tower","view":"{3D}","origin":[0,0,0],"bbox":[-1,-1,0,1,1,3],"elements":1}""");
            await w.WriteLineAsync("""{"t":"holo-meta","rev":1,"id":123,"cat":"Doors","name":"Single-Flush","level":"Level 1"}""");
            await w.WriteLineAsync("""{"t":"holo-mesh","rev":1,"id":123,"rgba":[1,1,1,1],"v":"AAAAAAAAAAAAAAAA","i":"AAA="}""");
            await w.WriteLineAsync("""{"t":"holo-end","rev":1,"tris":1,"truncated":false}""");
            var pick = await Line(r);
            lock (fromMac) fromMac.Add(pick!);
        });

        const string code = "K7QDM-2XPRT";
        var bridge = new HoloBridge(null, () => revitJson);
        using var listener = new GestureListener(IPAddress.Loopback, 0, code, (_, _) => Task.CompletedTask)
        {
            OnMessage = bridge.OnMac,
            OnChannel = bridge.OnChannel,
        };
        listener.Start();
        using var mac = new GestureSender("127.0.0.1", listener.Port, code, "test-mac");
        var got = new List<string>();
        var ended = new TaskCompletionSource();
        mac.Message += m =>
        {
            lock (got) got.Add(m["t"]!.GetValue<string>());
            if (m["t"]!.GetValue<string>() == "holo-end") ended.TrySetResult();
        };
        Assert.True(await mac.SendMessageAsync(new JsonObject { ["t"] = "holo", ["on"] = true, ["max_tris"] = 1000 }, default));
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(15));
        lock (got) Assert.Equal(new[] { "holo-begin", "holo-meta", "holo-mesh", "holo-end" }, got);

        Assert.True(await mac.SendMessageAsync(new JsonObject { ["t"] = "holo-select", ["ids"] = new JsonArray(123) }, default));
        await revitTask.WaitAsync(TimeSpan.FromSeconds(15));
        lock (fromMac)
        {
            Assert.Equal("holo", fromMac[0]["t"]!.GetValue<string>());
            Assert.Equal(123, fromMac[1]["ids"]![0]!.GetValue<long>());
        }
        revit.Stop();
    }

    [Fact]
    public async Task Without_the_Revit_add_in_the_Mac_is_told_so()
    {
        const string code = "K7QDM-2XPRT";
        var bridge = new HoloBridge(null, () => "/nonexistent/revit.json");
        using var listener = new GestureListener(IPAddress.Loopback, 0, code, (_, _) => Task.CompletedTask) { OnMessage = bridge.OnMac, OnChannel = bridge.OnChannel };
        listener.Start();
        using var mac = new GestureSender("127.0.0.1", listener.Port, code, "test-mac");
        var error = new TaskCompletionSource<string>();
        mac.Message += m => { if (m["t"]?.GetValue<string>() == "holo-error") error.TrySetResult(m["msg"]!.GetValue<string>()); };
        await mac.SendMessageAsync(new JsonObject { ["t"] = "holo", ["on"] = true }, default);
        Assert.Contains("add-in", await error.Task.WaitAsync(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task Gestures_still_reach_the_PC_on_the_same_link()
    {
        const string code = "K7QDM-2XPRT";
        var events = new TaskCompletionSource<GestureEvent>();
        using var listener = new GestureListener(IPAddress.Loopback, 0, code, (_, e) => { if (e.Kind == GestureKind.Move) events.TrySetResult(e); return Task.CompletedTask; })
        {
            OnMessage = (_, _, _) => Task.CompletedTask,
        };
        listener.Start();
        using var mac = new GestureSender("127.0.0.1", listener.Port, code, "test-mac");
        await mac.SendAsync(new[] { new GestureEvent(GestureKind.Move, 0.4, 0.6) }, default);
        var e = await events.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0.4, e.X, 5);
    }

    [Fact]
    public async Task The_glasses_app_link_wants_the_secret_first()
    {
        var info = Path.Combine(Directory.CreateTempSubdirectory("holo").FullName, "holo-local.json");
        using var local = new HoloLocal(0, info);
        var got = new TaskCompletionSource<JsonNode>();
        local.Received += m => got.TrySetResult(m);
        local.Start();
        var secret = JsonNode.Parse(File.ReadAllText(info))!["secret"]!.GetValue<string>();

        // Wrong secret: dropped, nothing delivered.
        using (var bad = new TcpClient())
        {
            await bad.ConnectAsync(IPAddress.Loopback, local.Port);
            var w = new StreamWriter(bad.GetStream()) { NewLine = "\n", AutoFlush = true };
            await w.WriteLineAsync("""{"t":"auth","secret":"nope"}""");
            await w.WriteLineAsync("""{"t":"holo","on":true}""");
            var r = new StreamReader(bad.GetStream());
            Assert.Null(await r.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.False(got.Task.IsCompleted);

        using var good = new TcpClient();
        await good.ConnectAsync(IPAddress.Loopback, local.Port);
        var gw = new StreamWriter(good.GetStream()) { NewLine = "\n", AutoFlush = true };
        await gw.WriteLineAsync(new JsonObject { ["t"] = "auth", ["secret"] = secret }.ToJsonString());
        await gw.WriteLineAsync("""{"t":"holo","on":true}""");
        var m = await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(m["on"]!.GetValue<bool>());

        // And the other way.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!local.HasClient && DateTime.UtcNow < deadline) await Task.Delay(20);
        await local.SendAsync(new JsonObject { ["t"] = "holo-begin", ["rev"] = 1 });
        var gr = new StreamReader(good.GetStream());
        Assert.Equal("holo-begin", JsonNode.Parse((await gr.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!)!["t"]!.GetValue<string>());
    }
}
