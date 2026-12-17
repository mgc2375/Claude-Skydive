namespace ClaudeSkydive.Perception;

/// <summary>
/// Splits each small frame into cells and remembers, per cell, when it last really changed. That
/// answers "did this area change since t?" and "has this area been still for n ms?" in microseconds,
/// and gives the changed regions to show an agent. Single-pixel flicker (a blinking text caret) is
/// not counted as a change.
/// </summary>
public sealed class ChangeTracker
{
    /// <summary>Cell size in frame pixels. With a 1/4-scale frame this is 32x32 screen pixels.</summary>
    public int Cell { get; }
    /// <summary>Per-pixel luminance difference (0-255) that counts as changed.</summary>
    public int PixelThreshold { get; init; } = 24;
    /// <summary>A cell is changed when more than this many of its pixels changed, spanning at least 2x2 pixels.</summary>
    public int MinPixels { get; init; } = 3;

    private Frame? _last;
    private byte[] _lastLuma = Array.Empty<byte>();
    private DateTime[] _lastChange = Array.Empty<DateTime>();
    private int _cols, _rows;
    private readonly object _gate = new();

    public ChangeTracker(int cell = 8) => Cell = Math.Max(2, cell);

    public Frame? Last { get { lock (_gate) return _last; } }

    /// <summary>Compares the frame with the previous one; returns the changed regions in screen pixels.</summary>
    public IReadOnlyList<RectPx> Ingest(Frame frame, Func<RectPx, bool>? ignore = null)
    {
        var luma = Luma(frame);
        lock (_gate)
        {
            var cols = (frame.Width + Cell - 1) / Cell;
            var rows = (frame.Height + Cell - 1) / Cell;
            if (_last is null || cols != _cols || rows != _rows || _last.Source != frame.Source)
            {
                // First frame, or the screen layout changed: everything counts as changed now.
                _cols = cols; _rows = rows;
                _lastChange = Enumerable.Repeat(frame.At, cols * rows).ToArray();
                _last = frame; _lastLuma = luma;
                return new[] { frame.Source };
            }

            var changed = new bool[cols * rows];
            var any = false;
            for (var cy = 0; cy < rows; cy++)
            for (var cx = 0; cx < cols; cx++)
            {
                int count = 0, minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                var y1 = Math.Min(frame.Height, (cy + 1) * Cell);
                var x1 = Math.Min(frame.Width, (cx + 1) * Cell);
                for (var y = cy * Cell; y < y1; y++)
                {
                    var row = y * frame.Width;
                    for (var x = cx * Cell; x < x1; x++)
                    {
                        if (Math.Abs(luma[row + x] - _lastLuma[row + x]) <= PixelThreshold) continue;
                        count++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
                // A change must cover an area: a one-pixel-wide line (a blinking text caret) is flicker, not a change.
                if (count <= MinPixels || maxX - minX < 1 || maxY - minY < 1) continue;
                var rect = CellRect(frame, cx, cy);
                if (ignore is not null && ignore(rect)) continue;
                changed[cy * cols + cx] = true;
                _lastChange[cy * cols + cx] = frame.At;
                any = true;
            }
            _last = frame;
            _lastLuma = luma;
            return any ? Merge(frame, changed, cols, rows) : Array.Empty<RectPx>();
        }
    }

    /// <summary>When anything in the region last changed (DateTime.MinValue if never seen).</summary>
    public DateTime LastChangeIn(RectPx region)
    {
        lock (_gate)
        {
            if (_last is null) return DateTime.MinValue;
            var latest = DateTime.MinValue;
            foreach (var i in CellsIn(_last, region))
                if (_lastChange[i] > latest) latest = _lastChange[i];
            return latest;
        }
    }

    /// <summary>Regions (merged cells) that changed after <paramref name="since"/>, in screen pixels.</summary>
    public IReadOnlyList<RectPx> ChangedSince(DateTime since, RectPx? within = null)
    {
        lock (_gate)
        {
            if (_last is null) return Array.Empty<RectPx>();
            var changed = new bool[_cols * _rows];
            var any = false;
            var cells = within is { } w ? CellsIn(_last, w) : Enumerable.Range(0, _cols * _rows);
            foreach (var i in cells)
                if (_lastChange[i] > since) { changed[i] = true; any = true; }
            return any ? Merge(_last, changed, _cols, _rows) : Array.Empty<RectPx>();
        }
    }

    private IEnumerable<int> CellsIn(Frame f, RectPx region)
    {
        var x0 = (int)Math.Floor((region.X - f.Source.X) / f.ScaleX / Cell);
        var y0 = (int)Math.Floor((region.Y - f.Source.Y) / f.ScaleY / Cell);
        var x1 = (int)Math.Ceiling((region.Right - f.Source.X) / f.ScaleX / Cell);
        var y1 = (int)Math.Ceiling((region.Bottom - f.Source.Y) / f.ScaleY / Cell);
        for (var y = Math.Max(0, y0); y < Math.Min(_rows, y1); y++)
        for (var x = Math.Max(0, x0); x < Math.Min(_cols, x1); x++)
            yield return y * _cols + x;
    }

    private RectPx CellRect(Frame f, int cx, int cy) => ToScreen(f, cx * Cell, cy * Cell, Cell, Cell);

    private static RectPx ToScreen(Frame f, int x, int y, int w, int h)
    {
        var sx = f.Source.X + (int)Math.Floor(x * f.ScaleX);
        var sy = f.Source.Y + (int)Math.Floor(y * f.ScaleY);
        var ex = Math.Min(f.Source.Right, f.Source.X + (int)Math.Ceiling((x + w) * f.ScaleX));
        var ey = Math.Min(f.Source.Bottom, f.Source.Y + (int)Math.Ceiling((y + h) * f.ScaleY));
        return new RectPx(sx, sy, ex - sx, ey - sy);
    }

    /// <summary>Groups touching changed cells (8-connected) into bounding boxes.</summary>
    private IReadOnlyList<RectPx> Merge(Frame f, bool[] changed, int cols, int rows)
    {
        var seen = new bool[changed.Length];
        var result = new List<RectPx>();
        var stack = new Stack<int>();
        for (var start = 0; start < changed.Length; start++)
        {
            if (!changed[start] || seen[start]) continue;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            stack.Push(start);
            seen[start] = true;
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                int cx = i % cols, cy = i / cols;
                minX = Math.Min(minX, cx); maxX = Math.Max(maxX, cx);
                minY = Math.Min(minY, cy); maxY = Math.Max(maxY, cy);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int nx = cx + dx, ny = cy + dy;
                    if (nx < 0 || ny < 0 || nx >= cols || ny >= rows) continue;
                    var j = ny * cols + nx;
                    if (changed[j] && !seen[j]) { seen[j] = true; stack.Push(j); }
                }
            }
            result.Add(ToScreen(f, minX * Cell, minY * Cell, (maxX - minX + 1) * Cell, (maxY - minY + 1) * Cell));
        }
        return result;
    }

    private static byte[] Luma(Frame f)
    {
        var luma = new byte[f.Width * f.Height];
        var bgr = f.Bgr;
        for (int i = 0, p = 0; i < luma.Length; i++, p += 3)
            luma[i] = (byte)((bgr[p] * 29 + bgr[p + 1] * 150 + bgr[p + 2] * 77) >> 8);
        return luma;
    }
}
