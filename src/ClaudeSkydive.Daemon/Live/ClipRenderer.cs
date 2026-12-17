using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Daemon.Live;

/// <summary>Draws a clip plan from the live screen: the base view, then each close-up with its caption.</summary>
internal static class ClipRenderer
{
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
    private static readonly Font LabelFont = new("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);

    public static ClipImage Render(ClipPlan plan, string format, int quality)
    {
        var m = plan.Monitor;
        // One full-resolution capture of the monitor; the base view and every close-up are cut from it.
        using var full = new Bitmap(m.Width, m.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
            g.CopyFromScreen(m.X, m.Y, 0, 0, new Size(m.Width, m.Height), CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);

        using var canvas = new Bitmap(plan.CanvasWidth, plan.CanvasHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.FromArgb(24, 24, 24));
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(full, new Rectangle(0, 0, plan.Base.ImageWidth, plan.Base.ImageHeight), new Rectangle(0, 0, m.Width, m.Height), GraphicsUnit.Pixel);
            if (plan.Crops.Count > 0)
            {
                using var outline = new Pen(Color.FromArgb(255, 200, 0), 1);
                foreach (var c in plan.Crops)
                {
                    var src = new Rectangle(c.Source.X - m.X, c.Source.Y - m.Y, c.Source.Width, c.Source.Height);
                    var dst = new Rectangle(c.Dest.X, c.Dest.Y, c.Dest.Width, c.Dest.Height);
                    g.DrawImage(full, dst, src, GraphicsUnit.Pixel);
                    g.FillRectangle(Brushes.Black, c.Dest.X, c.Dest.Y - ClipPlan.LabelHeight, Math.Max(c.Dest.Width, 120), ClipPlan.LabelHeight);
                    g.DrawString(c.Label, LabelFont, Brushes.Gold, c.Dest.X + 2, c.Dest.Y - ClipPlan.LabelHeight + 1);
                    // Outline where the close-up sits on the base view.
                    var (bx, by) = plan.Base.ToImage(new PointPx(c.Source.X, c.Source.Y));
                    g.DrawRectangle(outline, (float)bx, (float)by, (float)(c.Source.Width / plan.Base.Scale), (float)(c.Source.Height / plan.Base.Scale));
                    g.DrawString("#" + c.Index, LabelFont, Brushes.Gold, (float)bx + 1, (float)by + 1);
                }
            }
        }

        using var ms = new MemoryStream();
        if (format == "png")
        {
            canvas.Save(ms, ImageFormat.Png);
            return new ClipImage(ms.ToArray(), "image/png");
        }
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        canvas.Save(ms, Jpeg, p);
        return new ClipImage(ms.ToArray(), "image/jpeg");
    }
}
