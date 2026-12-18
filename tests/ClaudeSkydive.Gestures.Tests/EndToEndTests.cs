using System.Net;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Tests;

namespace ClaudeSkydive.Gestures.Tests;

public class GestureEndToEndTests
{
    [Fact]
    public async Task Gestures_from_another_device_move_click_and_point_here()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var eyes = new PerceptionHub();
        var agent = arbiter.Acquire("agent").Id;
        var settings = new GestureSettings { Code = "ABCDE-FGHJK", Port = 0, Listen = "127.0.0.1", Monitor = -1 };
        var screens = () => new List<RectPx> { new(0, 0, 1920, 1080) };
        using var receiver = new GestureReceiver(arbiter, eyes, screens, settings);
        receiver.Start();
        var port = receiver.Port!.Value;

        using var sender = new GestureSender("127.0.0.1", port, "abcde fghjk", "test mac");
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Move, 0.5, 0.5, Seq: 1) }, default);
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5, Seq: 2), new GestureEvent(GestureKind.Up, 0.5, 0.5, Seq: 3) }, default);
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Point, 0.25, 0.25, Seq: 4) }, default);
        for (var i = 0; i < 100 && !backend.Events.Any(e => e.Contains("up Left")); i++) await Task.Delay(20);
        for (var i = 0; i < 100 && !eyes.EventsAfter(0).Any(e => e.Kind == PerceptionEvent.Pointing); i++) await Task.Delay(20);

        Assert.Contains(backend.Events, e => e.Contains("move 960,540"));
        Assert.Contains(backend.Events, e => e.Contains("down Left"));
        Assert.Contains(backend.Events, e => e.Contains("up Left"));
        var pointing = Assert.Single(eyes.EventsAfter(0), e => e.Kind == PerceptionEvent.Pointing);
        Assert.Contains("(480, 270)", pointing.Text);
        // A person was at work: the agents wait, the person's cursor does not.
        Assert.Contains(arbiter.List(), c => c.Name == "you (test mac)");
        arbiter.NotifyHumanInput();
        var agentClick = arbiter.RunAsync(agent, new ClickGesture { X = 5, Y = 5 });
        await Task.Delay(300);
        Assert.False(agentClick.IsCompleted); // the agent waits while the person works
        arbiter.Release(agent);
    }

    [Fact]
    public async Task A_hand_that_only_points_never_holds_agents_up()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend);
        var agent = arbiter.Acquire("agent").Id;
        using var sink = new GestureSink(arbiter, null, () => new RectPx(0, 0, 1920, 1080), person: true);
        using var stop = new CancellationTokenSource();
        var pointing = Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                await sink.OnEvent("mac", new GestureEvent(GestureKind.Laser, 0.2 + i % 50 * 0.01, 0.5));
                await sink.OnEvent("mac", new GestureEvent(GestureKind.Move, 0.2 + i % 50 * 0.01, 0.5));
                await Task.Delay(30);
            }
        });
        await Task.Delay(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await arbiter.RunAsync(agent, new ClickGesture { X = 5, Y = 5 }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 1500, $"waited {sw.ElapsedMilliseconds} ms"); // it used to wait for the hand to go
        // A click of the hand still holds them for a moment.
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Down, 0.5, 0.5));
        await sink.OnEvent("mac", new GestureEvent(GestureKind.Up, 0.5, 0.5));
        sw.Restart();
        await arbiter.RunAsync(agent, new ClickGesture { X = 5, Y = 5 }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds >= 200, $"waited only {sw.ElapsedMilliseconds} ms");
        stop.Cancel();
        await pointing;
    }

    [Fact]
    public async Task A_sender_with_the_wrong_code_does_nothing()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend);
        var settings = new GestureSettings { Code = "ABCDE-FGHJK", Port = 0, Listen = "127.0.0.1" };
        using var receiver = new GestureReceiver(arbiter, null, () => new List<RectPx> { new(0, 0, 1920, 1080) }, settings);
        receiver.Start();
        var port = receiver.Port!.Value;
        using var sender = new GestureSender("127.0.0.1", port, "WRONG-CODE2", "intruder");
        await sender.SendAsync(new[] { new GestureEvent(GestureKind.Down, 0.5, 0.5, Seq: 1) }, default);
        await Task.Delay(300);
        Assert.Empty(backend.Events);
        Assert.Contains("pairing code", sender.Status);
    }
}

public class TrackerTests
{
    [Fact]
    public void The_palm_detectors_anchors_match_mediapipes_layout()
    {
        var a = HandTracker.Anchors();
        Assert.Equal(2016 * 2, a.Length);
        Assert.Equal(0.5f / 24, a[0], 5); // first cell centre of the 24x24 grid
        Assert.Equal(a[0], a[2], 5);      // two anchors per cell there
        Assert.Equal(0.5f / 12, a[1152 * 2], 5); // then the 12x12 grid
    }

    [Fact]
    public void The_crop_is_upright_on_the_hand()
    {
        // Hand pointing straight up: no rotation. Pointing right: a quarter turn.
        Assert.Equal(0, HandTracker.Upright(new Pt(100, 200), new Pt(100, 100)), 3);
        Assert.Equal(MathF.PI / 2, HandTracker.Upright(new Pt(100, 200), new Pt(200, 200)), 3);
    }

    /// <summary>The real models on a real photo, where the models and the frame are on disk (HAND_MODELS, HAND_FRAME).</summary>
    [Fact]
    public void A_real_hand_is_found_and_its_index_tip_is_above_its_wrist()
    {
        var dir = Environment.GetEnvironmentVariable("HAND_MODELS");
        var frame = Environment.GetEnvironmentVariable("HAND_FRAME"); // raw BGRA, 600x450
        if (dir is null || frame is null || !File.Exists(frame)) return;
        using var t = new HandTracker(Path.Combine(dir, "palm_detection_mediapipe_2023feb.onnx"), Path.Combine(dir, "handpose_estimation_mediapipe_2023feb.onnx"), gpu: false);
        var hand = t.Track(new CameraFrame(File.ReadAllBytes(frame), 600, 450, 600 * 4, DateTime.UtcNow));
        Assert.NotNull(hand);
        Assert.True(hand!.Score > 0.9);
        Assert.True(hand.Points[Hand.IndexTip].Y < hand.Points[Hand.Wrist].Y - 100);
    }
}
