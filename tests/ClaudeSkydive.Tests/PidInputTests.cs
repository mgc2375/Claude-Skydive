using System.Collections.Concurrent;
using ClaudeSkydive.Direct;

namespace ClaudeSkydive.Tests;

/// <summary>Two pretend apps side by side; every event an app gets is logged with the time it arrived.</summary>
internal sealed class FakeApps : IAppEvents
{
    public int EventDelayMs;
    public ConcurrentQueue<(int Pid, string What, long At)> Log { get; } = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    public HashSet<int> Refusing { get; } = new();

    public AppTarget? At(PointPx p) => p.X < 960 ? new AppTarget(101, "Left app", 11) : p.X < 1920 ? new AppTarget(202, "Right app", 22) : null;
    public string? Refuses(AppTarget app) => Refusing.Contains(app.Pid) ? $"{app.App} is asking for a password (secure input)" : null;

    private void Add(int pid, string what)
    {
        if (EventDelayMs > 0) Thread.Sleep(EventDelayMs);
        Log.Enqueue((pid, what, _clock.ElapsedMilliseconds));
    }

    public void Mouse(AppTarget app, AppMouse kind, PointPx p, MouseButton button, int clickCount, AppMods mods) =>
        Add(app.Pid, $"{kind.ToString().ToLowerInvariant()} {p.X},{p.Y}" + (clickCount > 1 ? $" x{clickCount}" : "") + (mods != AppMods.None ? $" {mods}" : ""));
    public void Scroll(AppTarget app, PointPx p, int dy, int dx, AppMods mods) => Add(app.Pid, $"scroll {dy},{dx}");
    public void Key(AppTarget app, ushort vk, bool down, AppMods mods) => Add(app.Pid, $"key {(down ? "down" : "up")} {vk:X2}" + (mods != AppMods.None ? $" {mods}" : ""));
    public void Text(AppTarget app, string text) => Add(app.Pid, $"text {text}");

    public List<string> Of(int pid) => Log.Where(e => e.Pid == pid).Select(e => e.What).ToList();
}

public class PidInputTests
{
    [Fact]
    public async Task A_click_goes_to_the_app_under_it_with_its_own_location_and_the_typing_follows()
    {
        var apps = new FakeApps();
        var input = new PidInput(apps);
        await input.RunAsync(1, new ClickGesture { X = 100, Y = 50, Count = 2 }, false, default);
        await input.RunAsync(1, new TypeGesture { Text = "FD30S" }, false, default);
        await input.RunAsync(1, new KeysGesture { Combo = "cmd+s" }, false, default);
        Assert.Equal(new[] { "move 100,50", "down 100,50", "up 100,50", "down 100,50 x2", "up 100,50 x2", "text FD30S", "key down 53 Command", "key up 53 Command" }, apps.Of(101));
        Assert.Empty(apps.Of(202));
    }

    [Fact]
    public async Task Two_apps_are_driven_at_the_same_time()
    {
        var apps = new FakeApps { EventDelayMs = 5 };
        var input = new PidInput(apps) { DragStepPx = 10, DragStepMs = 0 };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(
            Task.Run(() => input.RunAsync(1, new DragGesture { Path = { new[] { 100, 100 }, new[] { 300, 100 } } }, false, default)),
            Task.Run(() => input.RunAsync(2, new DragGesture { Path = { new[] { 1100, 100 }, new[] { 1300, 100 } } }, false, default)));
        var left = apps.Log.Where(e => e.Pid == 101).Select(e => e.At).ToList();
        var right = apps.Log.Where(e => e.Pid == 202).Select(e => e.At).ToList();
        // The two drags overlap in time instead of one waiting for the other.
        Assert.True(left.Min() < right.Max() && right.Min() < left.Max(), $"left {left.Min()}-{left.Max()}, right {right.Min()}-{right.Max()}");
        Assert.Equal("up 300,100", apps.Of(101).Last());
        Assert.Equal("up 1300,100", apps.Of(202).Last());
    }

    [Fact]
    public async Task Inside_one_app_a_drag_is_never_interrupted_by_another_hands_click()
    {
        var apps = new FakeApps { EventDelayMs = 2 };
        var input = new PidInput(apps) { DragStepPx = 10, DragStepMs = 1 };
        var drag = Task.Run(() => input.RunAsync(1, new DragGesture { Path = { new[] { 100, 100 }, new[] { 400, 100 } } }, false, default));
        await Task.Delay(10);
        var click = Task.Run(() => input.RunAsync(2, new ClickGesture { X = 500, Y = 500 }, false, default));
        await Task.WhenAll(drag, click);
        var events = apps.Of(101);
        var dragEnd = events.IndexOf("up 400,100");
        var clickAt = events.IndexOf("down 500,500");
        Assert.True(clickAt > dragEnd, string.Join(" | ", events));
    }

    [Fact]
    public async Task A_held_button_keeps_the_apps_turn_until_it_is_released()
    {
        var apps = new FakeApps();
        var input = new PidInput(apps);
        await input.RunAsync(1, new PressGesture { X = 100, Y = 100 }, false, default);
        var other = Task.Run(() => input.RunAsync(2, new ClickGesture { X = 200, Y = 200 }, false, default));
        await Task.Delay(100);
        Assert.False(other.IsCompleted);
        await input.RunAsync(1, new ReleaseGesture { X = 150, Y = 100 }, false, default);
        await other;
        var events = apps.Of(101);
        Assert.True(events.IndexOf("down 200,200") > events.IndexOf("up 150,100"), string.Join(" | ", events));
        Assert.Contains("drag 150,100", events); // moving with the button down is a drag event
    }

    [Fact]
    public async Task An_app_that_refuses_or_no_app_at_all_falls_back()
    {
        var apps = new FakeApps();
        apps.Refusing.Add(202);
        var input = new PidInput(apps);
        var refused = await Assert.ThrowsAsync<NotDirectException>(() => input.RunAsync(1, new ClickGesture { X = 1500, Y = 10 }, false, default));
        Assert.Contains("secure input", refused.Message);
        await Assert.ThrowsAsync<NotDirectException>(() => input.RunAsync(1, new ClickGesture { X = 2500, Y = 10 }, false, default));
        await Assert.ThrowsAsync<NotDirectException>(() => input.RunAsync(3, new TypeGesture { Text = "x" }, false, default));
    }

    [Fact]
    public async Task The_arbiter_uses_the_per_app_route_like_any_direct_route()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var apps = new FakeApps();
        arbiter.Direct = new PidInput(apps);
        var h = arbiter.Acquire("hand").Id;
        arbiter.SetRoute(h, InputRoute.Auto);
        var r = await arbiter.RunAsync(h, new ClickGesture { X = 100, Y = 100 });
        Assert.Contains("direct", r.Gesture);
        Assert.Contains("down 100,100", apps.Of(101));
        Assert.Empty(backend.Events);
        apps.Refusing.Add(101);
        await arbiter.RunAsync(h, new ClickGesture { X = 100, Y = 100 });
        Assert.Contains("1:move 100,100", backend.Events); // refused: the shared cursor instead
    }
}
