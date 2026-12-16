using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MultiCursor.Daemon;

internal static class ScreenCapture
{
    /// <summary>Every monitor in physical pixels, primary first.</summary>
    public static List<RectPx> Monitors() =>
        Screen.AllScreens.OrderByDescending(s => s.Primary)
            .Select(s => new RectPx(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height)).ToList();

    public static Shot Capture(RectPx region, int maxWidth, int maxHeight)
    {
        var mapping = ScreenMapping.Fit(region, maxWidth, maxHeight);
        using var full = new Bitmap(region.Width, region.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
            g.CopyFromScreen(region.X, region.Y, 0, 0, new Size(region.Width, region.Height),
                CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);

        Bitmap output = full;
        try
        {
            if (mapping.ImageWidth != region.Width || mapping.ImageHeight != region.Height)
            {
                output = new Bitmap(mapping.ImageWidth, mapping.ImageHeight, PixelFormat.Format24bppRgb);
                using var g = Graphics.FromImage(output);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(full, new Rectangle(0, 0, mapping.ImageWidth, mapping.ImageHeight));
            }
            using var ms = new MemoryStream();
            output.Save(ms, ImageFormat.Png);
            return new Shot(ms.ToArray(), mapping);
        }
        finally
        {
            if (!ReferenceEquals(output, full)) output.Dispose();
        }
    }
}
