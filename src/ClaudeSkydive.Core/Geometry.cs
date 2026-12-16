namespace ClaudeSkydive;

/// <summary>A point in physical screen pixels on the virtual desktop (may be negative on a left/top monitor).</summary>
public readonly record struct PointPx(int X, int Y)
{
    public override string ToString() => $"({X}, {Y})";
    public int DistanceTo(PointPx o) => (int)Math.Ceiling(Math.Sqrt((double)(X - o.X) * (X - o.X) + (double)(Y - o.Y) * (Y - o.Y)));
}

public readonly record struct RectPx(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(PointPx p) => p.X >= X && p.X < Right && p.Y >= Y && p.Y < Bottom;
    public override string ToString() => $"[{X}, {Y}, {Width} x {Height}]";
}

/// <summary>
/// How an image a client was shown maps back onto the screen. Agents give coordinates in the
/// image they saw; this turns them into exact screen pixels and refuses points outside it.
/// </summary>
public sealed record ScreenMapping(int OriginX, int OriginY, double Scale, int ImageWidth, int ImageHeight)
{
    /// <summary>Build a mapping that fits <paramref name="region"/> inside max width/height without upscaling.</summary>
    public static ScreenMapping Fit(RectPx region, int maxWidth, int maxHeight)
    {
        if (region.Width <= 0 || region.Height <= 0) throw new ArgumentException("The capture region is empty.");
        var scale = Math.Max(1.0, Math.Max((double)region.Width / Math.Max(1, maxWidth), (double)region.Height / Math.Max(1, maxHeight)));
        var w = (int)Math.Round(region.Width / scale);
        var h = (int)Math.Round(region.Height / scale);
        return new ScreenMapping(region.X, region.Y, scale, Math.Max(1, w), Math.Max(1, h));
    }

    public RectPx Region => new(OriginX, OriginY, (int)Math.Round(ImageWidth * Scale), (int)Math.Round(ImageHeight * Scale));

    public PointPx ToScreen(double imageX, double imageY)
    {
        if (double.IsNaN(imageX) || double.IsNaN(imageY) || imageX < 0 || imageY < 0 || imageX >= ImageWidth || imageY >= ImageHeight)
            throw new ArgumentOutOfRangeException(nameof(imageX),
                $"({imageX}, {imageY}) is outside the {ImageWidth} x {ImageHeight} screenshot.");
        // Aim at the centre of the screen pixels this image pixel covers.
        return new PointPx(OriginX + (int)Math.Floor((imageX + 0.5) * Scale), OriginY + (int)Math.Floor((imageY + 0.5) * Scale));
    }

    public (double X, double Y) ToImage(PointPx p) => ((p.X - OriginX) / Scale, (p.Y - OriginY) / Scale);
}
