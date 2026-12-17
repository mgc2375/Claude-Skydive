namespace ClaudeSkydive.Sight;

/// <summary>A remembered picture of something on screen, kept as luminance at full and quarter scale.</summary>
public sealed class Template
{
    public Template(string name, ScreenImage image)
    {
        Name = name;
        Width = image.Width;
        Height = image.Height;
        Luma = TemplateMatcher.Luma(image.Bgr, image.Width, image.Height);
    }
    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public byte[] Luma { get; }
}

/// <summary>
/// Finds a remembered picture on screen by normalised cross-correlation: coarse at quarter scale,
/// then refined at full scale around each coarse hit, so a whole-monitor search stays fast. Robust to
/// brightness and contrast changes; not to scaling or rotation (a toolbar icon looks the same each time).
/// </summary>
public static class TemplateMatcher
{
    public const double DefaultThreshold = 0.88;

    public static byte[] Luma(byte[] bgr, int w, int h)
    {
        var l = new byte[w * h];
        for (int i = 0, p = 0; i < l.Length; i++, p += 3) l[i] = (byte)((bgr[p] * 29 + bgr[p + 1] * 150 + bgr[p + 2] * 77) >> 8);
        return l;
    }

    public static IReadOnlyList<TargetHit> Find(Template t, ScreenImage screen, double threshold = DefaultThreshold, int max = 10)
    {
        if (t.Width > screen.Width || t.Height > screen.Height || t.Width < 4 || t.Height < 4) return Array.Empty<TargetHit>();
        var luma = Luma(screen.Bgr, screen.Width, screen.Height);
        const int f = 4;
        var coarse = new List<(int X, int Y)>();
        if (t.Width >= 4 * f && t.Height >= 4 * f)
        {
            // Quarter-scale pass, loose threshold: candidates only.
            var (sl, sw, sh) = Down(luma, screen.Width, screen.Height, f);
            var (tl, tw, th) = Down(t.Luma, t.Width, t.Height, f);
            foreach (var (x, y, s) in Scan(sl, sw, sh, tl, tw, th, 0, 0, sw - tw, sh - th))
                if (s >= threshold - 0.2) coarse.Add((x * f, y * f));
        }
        else
        {
            coarse.Add((-1, -1)); // small template: one full-scale pass over everything
        }

        var hits = new List<(int X, int Y, double S)>();
        foreach (var (cx, cy) in coarse.Take(200))
        {
            int x0, y0, x1, y1;
            if (cx < 0) { x0 = 0; y0 = 0; x1 = screen.Width - t.Width; y1 = screen.Height - t.Height; }
            else
            {
                x0 = Math.Max(0, cx - f); y0 = Math.Max(0, cy - f);
                x1 = Math.Min(screen.Width - t.Width, cx + f); y1 = Math.Min(screen.Height - t.Height, cy + f);
            }
            foreach (var h in Scan(luma, screen.Width, screen.Height, t.Luma, t.Width, t.Height, x0, y0, x1, y1))
                if (h.S >= threshold) hits.Add(h);
        }

        // Keep the best hit per place (non-maximum suppression), reading order.
        var kept = new List<(int X, int Y, double S)>();
        foreach (var h in hits.OrderByDescending(h => h.S))
            if (kept.All(k => Math.Abs(k.X - h.X) > t.Width / 2 || Math.Abs(k.Y - h.Y) > t.Height / 2)) kept.Add(h);
        return kept.Take(max)
            .OrderBy(h => h.Y / Math.Max(1, t.Height)).ThenBy(h => h.X)
            .Select(h => new TargetHit(new RectPx(screen.Region.X + h.X, screen.Region.Y + h.Y, t.Width, t.Height), $"image '{t.Name}'", Math.Round(h.S, 3)))
            .ToList();
    }

    private static IEnumerable<(int X, int Y, double S)> Scan(byte[] img, int iw, int ih, byte[] tpl, int tw, int th, int x0, int y0, int x1, int y1)
    {
        double tMean = 0;
        foreach (var v in tpl) tMean += v;
        tMean /= tpl.Length;
        double tVar = 0;
        foreach (var v in tpl) tVar += (v - tMean) * (v - tMean);
        if (tVar < 1e-6) yield break; // a flat template matches everything: refuse
        var n = tw * th;
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
        {
            double sum = 0, sum2 = 0, cross = 0;
            for (var j = 0; j < th; j++)
            {
                var ro = (y + j) * iw + x;
                var to = j * tw;
                for (var i = 0; i < tw; i++)
                {
                    double v = img[ro + i];
                    sum += v;
                    sum2 += v * v;
                    cross += v * (tpl[to + i] - tMean);
                }
            }
            var var = sum2 - sum * sum / n;
            if (var < 1e-6) continue;
            yield return (x, y, cross / Math.Sqrt(var * tVar));
        }
    }

    private static (byte[] L, int W, int H) Down(byte[] l, int w, int h, int f)
    {
        int dw = w / f, dh = h / f;
        var d = new byte[dw * dh];
        for (var y = 0; y < dh; y++)
        for (var x = 0; x < dw; x++)
        {
            var sum = 0;
            for (var j = 0; j < f; j++)
            for (var i = 0; i < f; i++) sum += l[(y * f + j) * w + x * f + i];
            d[y * dw + x] = (byte)(sum / (f * f));
        }
        return (d, dw, dh);
    }
}
