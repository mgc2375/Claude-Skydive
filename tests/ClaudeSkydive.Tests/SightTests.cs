using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Tests;

/// <summary>A synthetic screen: grey with a few drawn patterns; captures any region of it.</summary>
internal sealed class FakeScreen : IScreenReader
{
    public readonly int W, H;
    public readonly byte[] Bgr;
    public int Captures;
    public FakeScreen(int w = 1600, int h = 900, byte grey = 70)
    {
        W = w; H = h;
        Bgr = Enumerable.Repeat(grey, w * h * 3).ToArray();
    }

    /// <summary>An icon-like pattern: a ring with a diagonal, distinct from its background.</summary>
    public void DrawIcon(int x0, int y0, int size, int brightness = 0)
    {
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            int dx = x - size / 2, dy = y - size / 2;
            var r = Math.Sqrt(dx * dx + dy * dy);
            byte v = (byte)Math.Clamp((r > size * 0.3 && r < size * 0.45) || Math.Abs(x - y) < 3 ? 230 + brightness : 30 + brightness, 0, 255);
            var p = ((y0 + y) * W + x0 + x) * 3;
            Bgr[p] = Bgr[p + 1] = Bgr[p + 2] = v;
        }
    }

    public ScreenImage Capture(RectPx r)
    {
        Interlocked.Increment(ref Captures);
        var outp = new byte[r.Width * r.Height * 3];
        for (var y = 0; y < r.Height; y++)
            Array.Copy(Bgr, ((r.Y + y) * W + r.X) * 3, outp, y * r.Width * 3, r.Width * 3);
        return new ScreenImage(r, outp);
    }
}

internal sealed class FakeOcr : ITextReader
{
    public volatile List<TextHit> Lines = new();
    public int Reads;
    public Task<IReadOnlyList<TextHit>> ReadAsync(ScreenImage image, CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        return Task.FromResult<IReadOnlyList<TextHit>>(Lines.Where(l => image.Region.Contains(new PointPx(l.Bounds.X, l.Bounds.Y))).ToList());
    }
}

public class SightTests
{
    private static readonly RectPx Screen = new(0, 0, 1600, 900);

    [Fact]
    public void A_remembered_icon_is_found_again_elsewhere_even_brighter()
    {
        var screen = new FakeScreen();
        screen.DrawIcon(200, 150, 40);
        var finder = new Finder(screen, null, null, () => Screen);
        finder.Remember("save icon", new RectPx(200, 150, 40, 40));

        // Elsewhere, and with the theme a little lighter.
        var other = new FakeScreen();
        other.DrawIcon(1203, 611, 40, brightness: 18);
        var hits = TemplateMatcher.Find(new Template("save icon", screen.Capture(new RectPx(200, 150, 40, 40))), other.Capture(Screen));
        var hit = Assert.Single(hits);
        Assert.Equal(new RectPx(1203, 611, 40, 40), hit.Bounds);
        Assert.True(hit.Score > 0.95);
    }

    [Fact]
    public void Several_copies_come_back_in_reading_order_and_a_flat_patch_matches_nothing()
    {
        var screen = new FakeScreen();
        screen.DrawIcon(900, 100, 32);
        screen.DrawIcon(100, 500, 32);
        screen.DrawIcon(500, 100, 32);
        var tpl = new Template("x", screen.Capture(new RectPx(500, 100, 32, 32)));
        var hits = TemplateMatcher.Find(tpl, screen.Capture(Screen));
        Assert.Equal(new[] { 500, 900, 100 }, hits.Select(h => h.Bounds.X));
        var flat = new Template("flat", screen.Capture(new RectPx(10, 10, 32, 32)));
        Assert.Empty(TemplateMatcher.Find(flat, screen.Capture(Screen)));
    }

    [Fact]
    public async Task Text_is_found_and_narrowed_to_the_words_and_read_again_only_after_a_change()
    {
        var ocr = new FakeOcr { Lines = { new TextHit("Width  926 mm", new RectPx(100, 200, 260, 20)), new TextHit("OK    Cancel", new RectPx(600, 700, 240, 24)) } };
        var hub = new PerceptionHub();
        hub.AddFrame(Frames.Make(1, DateTime.UtcNow));
        var finder = new Finder(new FakeScreen(3840, 2160), ocr, hub, () => new RectPx(0, 0, 3840, 2160));
        var cancel = await finder.FindAsync(new Target { Text = "cancel" }, default);
        Assert.InRange(cancel.Center.X, 720, 840); // inside the line, toward its end where "Cancel" is
        await finder.FindAsync(new Target { Text = "OK" }, default);
        Assert.Equal(1, ocr.Reads); // cached: the screen did not change

        hub.AddFrame(Frames.Make(2, DateTime.UtcNow, (100, 100, 50, 50)));
        await finder.FindAsync(new Target { Text = "OK" }, default);
        Assert.Equal(2, ocr.Reads);

        var missing = await Assert.ThrowsAsync<GestureException>(() => finder.FindAsync(new Target { Text = "Apply" }, default));
        Assert.Contains("not on screen", missing.Message);
    }

    [Fact]
    public async Task A_wait_ends_when_text_appears_and_a_click_on_text_lands_on_it()
    {
        var ocr = new FakeOcr();
        var hub = new PerceptionHub();
        hub.AddFrame(Frames.Make(1, DateTime.UtcNow));
        var finder = new Finder(new FakeScreen(3840, 2160), ocr, hub, () => new RectPx(0, 0, 3840, 2160));
        hub.Finder = finder;
        var wait = hub.WaitAsync(new WatchCondition[] { new SeenCondition { Target = new Target { Text = "Saved" } } }, TimeSpan.FromSeconds(3));
        await Task.Delay(150);
        Assert.False(wait.IsCompleted);
        ocr.Lines = new() { new TextHit("Saved", new RectPx(1000, 50, 80, 20)) };
        hub.AddFrame(Frames.Make(2, DateTime.UtcNow, (250, 12, 20, 5))); // the area changed: look again
        var r = await wait;
        Assert.True(r.Met);

        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 }) { Finder = finder };
        var c = arbiter.Acquire("hand").Id;
        await arbiter.RunAsync(c, new ClickGesture { Target = new Target { Text = "saved" } });
        Assert.Contains("1:move 1040,60", backend.Events);
    }
}
