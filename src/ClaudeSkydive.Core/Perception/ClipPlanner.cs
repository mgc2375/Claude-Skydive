namespace ClaudeSkydive.Perception;

/// <summary>One close-up in a clip: a screen region, where it sits on the clip image, and its caption.</summary>
public sealed record ClipCrop(int Index, RectPx Source, RectPx Dest, string Label);

/// <summary>
/// The layout of one look: a downscaled base view of the monitor (the coordinate space a brain
/// acts in) with sharp close-ups of what changed packed beneath it, inside a pixel budget.
/// </summary>
public sealed record ClipPlan(RectPx Monitor, ScreenMapping Base, int CanvasWidth, int CanvasHeight, IReadOnlyList<ClipCrop> Crops)
{
    public const int LabelHeight = 16;
}

/// <summary>
/// Spends an image budget where it matters, like a video encoder: the still screen once at low
/// resolution, motion at full resolution. Claude bills images by area (about width * height / 750
/// tokens), so a still screen costs little and detail goes to what changed.
/// </summary>
public static class ClipPlanner
{
    public const int TokensToPixels = 750;
    public const int MaxCrops = 8;
    public const int CropMaxWidth = 640, CropMaxHeight = 400;

    public static ClipPlan Plan(RectPx monitor, IReadOnlyList<RectPx> changed, IReadOnlyList<RectPx> priority,
        int budgetTokens, int maxBaseWidth = 1280, int maxBaseHeight = 800)
    {
        var budget = Math.Max(400, budgetTokens) * (long)TokensToPixels;
        var withCrops = changed.Count > 0;

        // The base view: as large as allowed, but leave room for close-ups when something changed.
        var mapping = ScreenMapping.Fit(monitor, maxBaseWidth, maxBaseHeight);
        var baseShare = withCrops ? 0.55 : 1.0;
        while ((long)mapping.ImageWidth * mapping.ImageHeight > budget * baseShare && mapping.ImageWidth > 320)
            mapping = ScreenMapping.Fit(monitor, (int)(mapping.ImageWidth * 0.9), (int)(mapping.ImageHeight * 0.9));

        var canvasWidth = Math.Max(mapping.ImageWidth, withCrops ? CropMaxWidth : 0);
        var crops = new List<ClipCrop>();
        var y = mapping.ImageHeight;

        // Close-ups only add anything if the base view shrank the screen noticeably.
        if (withCrops && mapping.Scale > 1.25)
        {
            var pri = priority.Select(r => Clamp(Pad(r, 12), monitor)).Where(r => r.Width > 0 && r.Height > 0).ToList();
            var candidates = MergeOverlapping(changed.Select(r => Clamp(Pad(r, 12), monitor)).Where(r => r.Width > 0 && r.Height > 0)
                    .Concat(pri).ToList())
                .OrderByDescending(r => pri.Any(p => Intersects(p, r)))
                .ThenByDescending(r => (long)r.Width * r.Height)
                .ToList();

            var used = (long)canvasWidth * mapping.ImageHeight;
            int x = 0, rowHeight = 0;
            foreach (var r in candidates)
            {
                if (crops.Count >= MaxCrops) break;
                var s = Math.Min(1.0, Math.Min((double)CropMaxWidth / r.Width, (double)CropMaxHeight / r.Height));
                // Don't show a crop at no better resolution than the base view already gives.
                if (s * mapping.Scale < 1.25) continue;
                int w = Math.Max(1, (int)Math.Round(r.Width * s)), h = Math.Max(1, (int)Math.Round(r.Height * s));
                if (x > 0 && x + w > canvasWidth) { y += rowHeight; x = 0; rowHeight = 0; }
                var cellHeight = h + ClipPlan.LabelHeight;
                var newUsed = (long)canvasWidth * (y + Math.Max(rowHeight, cellHeight));
                if (newUsed > budget) continue;
                var (bx, by) = mapping.ToImage(new PointPx(r.X, r.Y));
                crops.Add(new ClipCrop(crops.Count + 1, r, new RectPx(x, y + ClipPlan.LabelHeight, w, h),
                    $"#{crops.Count + 1} at ({bx:0},{by:0}) {r.Width / mapping.Scale:0}x{r.Height / mapping.Scale:0}" + (s < 1 ? $" (x{s:0.##})" : "")));
                x += w + 4;
                rowHeight = Math.Max(rowHeight, cellHeight);
                used = newUsed;
            }
            y += rowHeight;
        }
        return new ClipPlan(monitor, mapping, canvasWidth, Math.Max(mapping.ImageHeight, y), crops);
    }

    private static RectPx Pad(RectPx r, int p) => new(r.X - p, r.Y - p, r.Width + 2 * p, r.Height + 2 * p);

    private static RectPx Clamp(RectPx r, RectPx bounds)
    {
        var x0 = Math.Max(r.X, bounds.X);
        var y0 = Math.Max(r.Y, bounds.Y);
        var x1 = Math.Min(r.Right, bounds.Right);
        var y1 = Math.Min(r.Bottom, bounds.Bottom);
        return new RectPx(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private static bool Intersects(RectPx a, RectPx b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static List<RectPx> MergeOverlapping(List<RectPx> rects)
    {
        var list = rects.ToList();
        bool merged;
        do
        {
            merged = false;
            for (var i = 0; i < list.Count && !merged; i++)
            for (var j = i + 1; j < list.Count && !merged; j++)
            {
                if (!Intersects(list[i], list[j])) continue;
                list[i] = PerceptionHub.Union(new[] { list[i], list[j] });
                list.RemoveAt(j);
                merged = true;
            }
        } while (merged);
        return list;
    }
}
