using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

internal static class Frames
{
    public static readonly RectPx Screen = new(0, 0, 3840, 2160);

    /// <summary>A 960x540 frame of the 4K screen (1 frame px = 4 screen px), grey, with optional white boxes (frame px).</summary>
    public static Frame Make(long seq, DateTime at, params (int X, int Y, int W, int H)[] boxes)
    {
        const int w = 960, h = 540;
        var bgr = Enumerable.Repeat((byte)60, w * h * 3).ToArray();
        foreach (var (bx, by, bw, bh) in boxes)
            for (var y = by; y < by + bh; y++)
            for (var x = bx; x < bx + bw; x++)
            {
                var p = (y * w + x) * 3;
                bgr[p] = bgr[p + 1] = bgr[p + 2] = 250;
            }
        return new Frame(seq, at, w, h, bgr, Screen);
    }
}

public class ChangeTrackerTests
{
    [Fact]
    public void A_changed_area_is_found_in_screen_pixels_and_a_blinking_caret_is_not()
    {
        var t = new ChangeTracker(cell: 8);
        var t0 = DateTime.UtcNow;
        t.Ingest(Frames.Make(1, t0));
        // A 40x24 frame-px dialog appears at (400, 200), and a 1-px wide caret blinks elsewhere.
        var changed = t.Ingest(Frames.Make(2, t0.AddMilliseconds(50), (400, 200, 40, 24), (100, 100, 1, 6)));
        var r = Assert.Single(changed);
        Assert.True(r.X <= 1600 && r.Right >= 1760 && r.Y <= 800 && r.Bottom >= 896, r.ToString());
        Assert.True(r.Width <= 40 * 4 + 64 && r.Height <= 24 * 4 + 64, $"tight around the change: {r}");
        Assert.True(t.LastChangeIn(new RectPx(1600, 800, 100, 100)) > t0);
        Assert.True(t.LastChangeIn(new RectPx(380, 380, 60, 60)) < t0.AddMilliseconds(50), "the caret area did not count as changed");
        Assert.NotEmpty(t.ChangedSince(t0.AddMilliseconds(10)));
        Assert.Empty(t.ChangedSince(t0.AddMilliseconds(60)));
    }
}

public class PerceptionHubTests
{
    [Fact]
    public async Task A_wait_ends_the_moment_its_area_changes()
    {
        var hub = new PerceptionHub();
        hub.AddFrame(Frames.Make(1, DateTime.UtcNow));
        var wait = hub.WaitAsync(new WatchCondition[] { new ChangedCondition { Region = new[] { 1600, 800, 200, 200 } } }, TimeSpan.FromSeconds(5));
        hub.AddFrame(Frames.Make(2, DateTime.UtcNow, (0, 0, 20, 20)));      // elsewhere: not met
        Assert.False(wait.IsCompleted);
        hub.AddFrame(Frames.Make(3, DateTime.UtcNow, (0, 0, 20, 20), (410, 210, 20, 20))); // inside
        var r = await wait;
        Assert.True(r.Met);
        Assert.True(r.ElapsedMs < 1000);
    }

    [Fact]
    public async Task Stable_waits_for_the_area_to_stop_changing()
    {
        var hub = new PerceptionHub();
        hub.AddFrame(Frames.Make(1, DateTime.UtcNow));
        var wait = hub.WaitAsync(new WatchCondition[] { new StableCondition { Ms = 150 } }, TimeSpan.FromSeconds(5));
        for (var i = 0; i < 5; i++)
        {
            hub.AddFrame(Frames.Make(2 + i, DateTime.UtcNow, (i * 30, 0, 20, 20)));
            await Task.Delay(40);
            Assert.False(wait.IsCompleted, "still changing");
        }
        var settleStart = DateTime.UtcNow;
        while (!wait.IsCompleted && DateTime.UtcNow - settleStart < TimeSpan.FromSeconds(2))
        {
            hub.AddFrame(Frames.Make(10, DateTime.UtcNow, (120, 0, 20, 20))); // same picture: no change
            await Task.Delay(20);
        }
        var r = await wait;
        Assert.True(r.Met);
    }

    [Fact]
    public async Task Ui_events_and_timeouts()
    {
        var hub = new PerceptionHub();
        var wait = hub.WaitAsync(new WatchCondition[] { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "type prop" } }, TimeSpan.FromSeconds(5));
        hub.Add(UiKinds.WindowOpened, "window opened", ui: new UiInfo("Warning", "Window", null, "Warning", null, null));
        Assert.False(wait.IsCompleted);
        hub.Add(UiKinds.WindowOpened, "window opened", ui: new UiInfo("Type Properties", "Window", null, "Type Properties", new RectPx(10, 10, 300, 200), null));
        Assert.Equal(0, (await wait).Index);

        var none = await hub.WaitAsync(new WatchCondition[] { new UiCondition { Kind = UiKinds.MenuOpened } }, TimeSpan.FromMilliseconds(100));
        Assert.False(none.Met);
    }
}

public class ClipPlannerTests
{
    [Fact]
    public void A_still_screen_is_one_base_view_inside_the_budget()
    {
        var plan = ClipPlanner.Plan(Frames.Screen, Array.Empty<RectPx>(), Array.Empty<RectPx>(), 3000);
        Assert.Empty(plan.Crops);
        Assert.True((long)plan.CanvasWidth * plan.CanvasHeight <= 3000L * ClipPlanner.TokensToPixels);
        Assert.Equal(16.0 / 9, (double)plan.Base.ImageWidth / plan.Base.ImageHeight, 2);
    }

    [Fact]
    public void Changes_get_sharp_close_ups_and_the_whole_clip_stays_in_budget()
    {
        var changes = new[] { new RectPx(1600, 800, 300, 200), new RectPx(100, 1900, 120, 40) };
        var plan = ClipPlanner.Plan(Frames.Screen, changes, Array.Empty<RectPx>(), 3000);
        Assert.NotEmpty(plan.Crops);
        Assert.True((long)plan.CanvasWidth * plan.CanvasHeight <= 3000L * ClipPlanner.TokensToPixels);
        var big = plan.Crops.First(c => c.Source.Width >= 300);
        Assert.Equal(big.Source.Width, big.Dest.Width); // full screen resolution: not scaled down
        Assert.True(plan.Crops.All(c => c.Dest.Y >= plan.Base.ImageHeight), "close-ups sit below the base view");
        Assert.Contains("at (", big.Label);
    }

    [Fact]
    public void No_close_ups_when_the_base_view_is_already_sharp()
    {
        var small = new RectPx(0, 0, 1280, 720);
        var plan = ClipPlanner.Plan(small, new[] { new RectPx(10, 10, 100, 100) }, Array.Empty<RectPx>(), 3000);
        Assert.Empty(plan.Crops);
    }

    [Fact]
    public async Task Eyes_that_may_sleep_open_for_whoever_uses_them()
    {
        var hub = new PerceptionHub { SleepAfter = TimeSpan.FromMilliseconds(150) };
        Assert.False(hub.Wanted);
        hub.FellAsleep();
        Assert.True(hub.Asleep);

        var waking = hub.WakeAsync();
        Assert.True(hub.Wanted);
        Assert.False(waking.IsCompleted); // the first frame has not arrived
        hub.AddFrame(Frames.Make(1, DateTime.UtcNow));
        await waking;
        Assert.False(hub.Asleep);

        await Task.Delay(250);
        Assert.False(hub.Wanted); // nobody used them for a while
        using var stop = new CancellationTokenSource();
        var wait = hub.WaitAsync(new WatchCondition[] { new StableCondition { Ms = 60_000 } }, TimeSpan.FromSeconds(30), stop.Token);
        Assert.True(hub.Wanted); // someone waits for something on screen
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public void Eyes_stay_open_unless_told_they_may_sleep() => Assert.True(new PerceptionHub().Wanted);
}
