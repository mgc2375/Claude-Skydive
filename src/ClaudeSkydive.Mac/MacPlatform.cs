using System.Text.Json.Nodes;
using ClaudeSkydive.Board;
using ClaudeSkydive.Direct;
using ClaudeSkydive.Host;
using ClaudeSkydive.Mac.Native;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Mac;

/// <summary>
/// macOS for the shared live pipeline. Screen units are points (what CoreGraphics, AX and events use);
/// captures come from ScreenCaptureKit at the size asked for, text from Vision, events from AX.
/// </summary>
internal sealed class MacPlatform : IPlatform
{
    private Sd.UiCallback? _ui; // kept alive while native code holds it

    public string Name => "macOS";
    public string AccessibilityName => "macOS accessibility (AX)";
    public List<RectPx> Monitors() => Sd.Displays();
    public IScreenReader Screen { get; } = new MacScreenReader();

    public static RectPx Desktop()
    {
        var d = Sd.Displays();
        if (d.Count == 0) return new RectPx(0, 0, 1440, 900);
        int x0 = d.Min(r => r.X), y0 = d.Min(r => r.Y), x1 = d.Max(r => r.Right), y1 = d.Max(r => r.Bottom);
        return new RectPx(x0, y0, x1 - x0, y1 - y0);
    }

    public Frame? GrabFrame(long seq, int maxWidth)
    {
        var screen = Desktop();
        var scale = Math.Max(1.0, (double)screen.Width / maxWidth);
        int w = Math.Max(1, (int)Math.Round(screen.Width / scale)), h = Math.Max(1, (int)Math.Round(screen.Height / scale));
        byte[] bgra;
        try { bgra = Sd.Capture(screen, w, h); }
        catch (GestureException) { return null; } // no permission yet, or the screen is locked
        return new Frame(seq, DateTime.UtcNow, w, h, Pixels.ToBgr(bgra), screen);
    }

    /// <summary>One capture per piece at exactly the size it is drawn (the OS scales), composed here, captions by the OS.</summary>
    public ClipImage Render(ClipPlan plan, string format, int quality)
    {
        int cw = plan.CanvasWidth, ch = plan.CanvasHeight;
        var canvas = new byte[cw * ch * 4];
        for (var i = 0; i < canvas.Length; i += 4) { canvas[i] = 24; canvas[i + 1] = 24; canvas[i + 2] = 24; canvas[i + 3] = 255; }
        var b = plan.Base;
        Pixels.Blit(Sd.Capture(plan.Monitor, b.ImageWidth, b.ImageHeight), b.ImageWidth, b.ImageHeight, canvas, cw, ch, 0, 0);
        foreach (var c in plan.Crops)
        {
            Pixels.Blit(Sd.Capture(c.Source, c.Dest.Width, c.Dest.Height), c.Dest.Width, c.Dest.Height, canvas, cw, ch, c.Dest.X, c.Dest.Y);
            Pixels.Fill(canvas, cw, ch, new RectPx(c.Dest.X, c.Dest.Y - ClipPlan.LabelHeight, Math.Max(c.Dest.Width, 120), ClipPlan.LabelHeight), 0, 0, 0);
            Sd.DrawText(canvas, cw, ch, c.Dest.X + 2, c.Dest.Y - ClipPlan.LabelHeight + 1, c.Label, 0xFFC800, 10);
            // Where the close-up sits on the base view.
            var (bx, by) = b.ToImage(new PointPx(c.Source.X, c.Source.Y));
            var outline = new RectPx((int)bx, (int)by, (int)Math.Round(c.Source.Width / b.Scale), (int)Math.Round(c.Source.Height / b.Scale));
            Pixels.Outline(canvas, cw, ch, outline, 255, 200, 0);
            Sd.DrawText(canvas, cw, ch, outline.X + 1, outline.Y + 1, "#" + c.Index, 0xFFC800, 10);
        }
        var png = format == "png";
        return new ClipImage(Sd.Encode(canvas, cw, ch, png, quality), png ? "image/png" : "image/jpeg");
    }

    /// <summary>A screenshot for an agent: the region at the size its mapping says.</summary>
    public static Shot Capture(CaptureRequest request)
    {
        var mapping = ScreenMapping.Fit(request.Region, request.MaxWidth, request.MaxHeight);
        var bgra = Sd.Capture(request.Region, mapping.ImageWidth, mapping.ImageHeight);
        var png = request.Format == "png";
        return new Shot(Sd.Encode(bgra, mapping.ImageWidth, mapping.ImageHeight, png, request.Quality), png ? "image/png" : "image/jpeg", mapping);
    }

    public byte[] Encode(byte[] bgr, int width, int height, bool png, int quality) =>
        Sd.Encode(Pixels.ToBgra(bgr, width, height, 1), width, height, png, quality);

    public ITextReader? CreateTextReader(out string why)
    {
        why = "Vision text recognition (on this Mac)";
        return new MacOcr();
    }

    public IDisposable? WatchUi(Action<string, UiInfo> sink, out string why)
    {
        why = "";
        _ui = (kind, json) =>
        {
            try
            {
                var name = kind switch
                {
                    1 => UiKinds.WindowOpened, 2 => UiKinds.WindowClosed, 3 => UiKinds.Focus,
                    4 => UiKinds.MenuOpened, 5 => UiKinds.MenuClosed, 6 => UiKinds.Value, _ => null,
                };
                if (name is null) return;
                var n = JsonNode.Parse(System.Runtime.InteropServices.Marshal.PtrToStringUTF8(json) ?? "{}")!;
                string? S(string k) => n[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                RectPx? bounds = n["bounds"] is JsonArray a && a.Count == 4
                    ? new RectPx(a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), a[2]!.GetValue<int>(), a[3]!.GetValue<int>()) : null;
                sink(name, new UiInfo(S("name"), S("control_type"), S("automation_id"), S("window"), bounds, S("value")));
            }
            catch { /* one bad event never stops the rest */ }
        };
        if (Sd.sd_watch_ui(_ui) == 0) { why = Sd.LastError; return null; }
        return new Nothing();
    }

    public IDirectRoute? CreateDirect(out string why)
    {
        why = "events straight into each app (no shared cursor; apps in parallel, one hand per app at a time)";
        return new PidInput(new MacAppEvents());
    }

    private sealed class Nothing : IDisposable { public void Dispose() { } }
}

internal sealed class MacScreenReader : IScreenReader
{
    /// <summary>Full resolution in screen points (Retina displays are read at one pixel per point).</summary>
    public ScreenImage Capture(RectPx region) => new(region, Pixels.ToBgr(Sd.Capture(region, region.Width, region.Height)));
}

internal sealed class MacOcr : ITextReader
{
    public Task<IReadOnlyList<TextHit>> ReadAsync(ScreenImage image, CancellationToken ct) => Task.Run<IReadOnlyList<TextHit>>(() =>
    {
        // Small text reads better a little larger: up to 2x, as on Windows.
        var factor = image.Height < 400 ? 2 : 1;
        int w = image.Width * factor, h = image.Height * factor;
        var bgra = Pixels.ToBgra(image.Bgr, image.Width, image.Height, factor);
        var json = Sd.Ocr(bgra, w, h) ?? throw new GestureException(ErrorCodes.Failed, $"text recognition failed: {Sd.LastError}");
        return JsonNode.Parse(json)!.AsArray().Select(n => new TextHit(n!["t"]!.GetValue<string>(), new RectPx(
            image.Region.X + n["x"]!.GetValue<int>() / factor, image.Region.Y + n["y"]!.GetValue<int>() / factor,
            Math.Max(1, n["w"]!.GetValue<int>() / factor), Math.Max(1, n["h"]!.GetValue<int>() / factor)))).ToList();
    }, ct);
}

/// <summary>Pixel buffers: BGRA from the OS, BGR for the core.</summary>
internal static class Pixels
{
    public static byte[] ToBgr(byte[] bgra)
    {
        var bgr = new byte[bgra.Length / 4 * 3];
        for (int i = 0, j = 0; i < bgra.Length; i += 4, j += 3) { bgr[j] = bgra[i]; bgr[j + 1] = bgra[i + 1]; bgr[j + 2] = bgra[i + 2]; }
        return bgr;
    }

    /// <summary>BGR to BGRA, optionally enlarged by an integer factor (nearest neighbour is enough for OCR at 2x).</summary>
    public static byte[] ToBgra(byte[] bgr, int w, int h, int factor)
    {
        int ow = w * factor, oh = h * factor;
        var o = new byte[ow * oh * 4];
        for (var y = 0; y < oh; y++)
        {
            var sy = y / factor;
            for (var x = 0; x < ow; x++)
            {
                var s = (sy * w + x / factor) * 3;
                var d = (y * ow + x) * 4;
                o[d] = bgr[s]; o[d + 1] = bgr[s + 1]; o[d + 2] = bgr[s + 2]; o[d + 3] = 255;
            }
        }
        return o;
    }

    public static void Blit(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, int x, int y)
    {
        for (var row = 0; row < sh; row++)
        {
            var ty = y + row;
            if (ty < 0 || ty >= dh) continue;
            var x0 = Math.Max(0, x);
            var x1 = Math.Min(dw, x + sw);
            if (x1 <= x0) continue;
            Buffer.BlockCopy(src, (row * sw + (x0 - x)) * 4, dst, (ty * dw + x0) * 4, (x1 - x0) * 4);
        }
    }

    public static void Fill(byte[] dst, int dw, int dh, RectPx r, byte red, byte green, byte blue)
    {
        for (var y = Math.Max(0, r.Y); y < Math.Min(dh, r.Bottom); y++)
            for (var x = Math.Max(0, r.X); x < Math.Min(dw, r.Right); x++)
            {
                var d = (y * dw + x) * 4;
                dst[d] = blue; dst[d + 1] = green; dst[d + 2] = red; dst[d + 3] = 255;
            }
    }

    public static void Outline(byte[] dst, int dw, int dh, RectPx r, byte red, byte green, byte blue)
    {
        Fill(dst, dw, dh, new RectPx(r.X, r.Y, r.Width, 1), red, green, blue);
        Fill(dst, dw, dh, new RectPx(r.X, r.Bottom - 1, r.Width, 1), red, green, blue);
        Fill(dst, dw, dh, new RectPx(r.X, r.Y, 1, r.Height), red, green, blue);
        Fill(dst, dw, dh, new RectPx(r.Right - 1, r.Y, 1, r.Height), red, green, blue);
    }
}
