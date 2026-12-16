using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using ClaudeSkydive.Sight;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace ClaudeSkydive.Daemon.Sight;

/// <summary>Any screen region at full resolution, with one GDI copy.</summary>
internal sealed class GdiScreenReader : IScreenReader
{
    public ScreenImage Capture(RectPx r)
    {
        using var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.Width, r.Height), CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
        var data = bmp.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var bgr = new byte[r.Width * r.Height * 3];
            for (var y = 0; y < r.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bgr, y * r.Width * 3, r.Width * 3);
            return new ScreenImage(r, bgr);
        }
        finally { bmp.UnlockBits(data); }
    }
}

/// <summary>
/// Windows' own OCR engine (in every Windows 10/11, no download). UI text is small, so regions are
/// enlarged before reading - the engine is much more accurate on large glyphs - and the boxes are
/// scaled back to screen pixels.
/// </summary>
internal sealed class WindowsOcr : ITextReader
{
    private readonly OcrEngine _engine;
    private readonly SemaphoreSlim _one = new(1, 1);

    private WindowsOcr(OcrEngine engine) => _engine = engine;

    public static WindowsOcr? TryCreate(out string why)
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
            if (engine is null) { why = "no OCR language is installed (Settings > Time & language > Language: add one with Optical character recognition)."; return null; }
            why = $"Windows OCR ({engine.RecognizerLanguage.DisplayName})";
            return new WindowsOcr(engine);
        }
        catch (Exception ex) { why = $"Windows OCR is not available: {ex.Message}"; return null; }
    }

    public async Task<IReadOnlyList<TextHit>> ReadAsync(ScreenImage image, CancellationToken ct)
    {
        var max = (int)OcrEngine.MaxImageDimension;
        var scale = Math.Min(2.0, Math.Min((double)max / image.Width, (double)max / image.Height));
        if (scale > 1.4 && Math.Max(image.Width, image.Height) * scale > max) scale = 1.0;
        scale = Math.Max(0.1, scale);
        int w = Math.Max(1, (int)(image.Width * scale)), h = Math.Max(1, (int)(image.Height * scale));
        var bgra = Scale(image, w, h);

        await _one.WaitAsync(ct).ConfigureAwait(false); // the engine is not re-entrant
        try
        {
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            var result = await _engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
            var hits = new List<TextHit>();
            foreach (var line in result.Lines)
            {
                if (line.Words.Count == 0) continue;
                double x0 = line.Words.Min(wd => wd.BoundingRect.X), y0 = line.Words.Min(wd => wd.BoundingRect.Y);
                double x1 = line.Words.Max(wd => wd.BoundingRect.X + wd.BoundingRect.Width), y1 = line.Words.Max(wd => wd.BoundingRect.Y + wd.BoundingRect.Height);
                hits.Add(new TextHit(line.Text, new RectPx(
                    image.Region.X + (int)(x0 / scale), image.Region.Y + (int)(y0 / scale),
                    Math.Max(1, (int)((x1 - x0) / scale)), Math.Max(1, (int)((y1 - y0) / scale)))));
            }
            return hits;
        }
        finally { _one.Release(); }
    }

    /// <summary>BGR to BGRA, resized with bilinear filtering.</summary>
    private static byte[] Scale(ScreenImage img, int w, int h)
    {
        var dst = new byte[w * h * 4];
        double sx = (double)img.Width / w, sy = (double)img.Height / h;
        for (var y = 0; y < h; y++)
        {
            var fy = Math.Min(img.Height - 1.001, (y + 0.5) * sy - 0.5);
            int y0 = Math.Max(0, (int)fy), y1 = Math.Min(img.Height - 1, y0 + 1);
            var ty = Math.Max(0, fy - y0);
            for (var x = 0; x < w; x++)
            {
                var fx = Math.Min(img.Width - 1.001, (x + 0.5) * sx - 0.5);
                int x0 = Math.Max(0, (int)fx), x1 = Math.Min(img.Width - 1, x0 + 1);
                var tx = Math.Max(0, fx - x0);
                for (var c = 0; c < 3; c++)
                {
                    double a = img.Bgr[(y0 * img.Width + x0) * 3 + c], b = img.Bgr[(y0 * img.Width + x1) * 3 + c];
                    double d = img.Bgr[(y1 * img.Width + x0) * 3 + c], e = img.Bgr[(y1 * img.Width + x1) * 3 + c];
                    dst[(y * w + x) * 4 + c] = (byte)Math.Round((a * (1 - tx) + b * tx) * (1 - ty) + (d * (1 - tx) + e * tx) * ty);
                }
                dst[(y * w + x) * 4 + 3] = 255;
            }
        }
        return dst;
    }
}
