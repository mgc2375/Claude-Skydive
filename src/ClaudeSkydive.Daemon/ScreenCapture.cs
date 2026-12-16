using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ClaudeSkydive.Daemon;

/// <summary>
/// One GDI StretchBlt straight from the screen into a bitmap of the final size (HALFTONE filtering),
/// then one encode. No full-resolution intermediate copy, no second resize pass.
/// </summary>
internal static class ScreenCapture
{
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>Every monitor in physical pixels, primary first.</summary>
    public static List<RectPx> Monitors() =>
        Screen.AllScreens.OrderByDescending(s => s.Primary)
            .Select(s => new RectPx(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height)).ToList();

    public static Shot Capture(CaptureRequest request)
    {
        var region = request.Region;
        var mapping = ScreenMapping.Fit(region, request.MaxWidth, request.MaxHeight);
        using var bitmap = new Bitmap(mapping.ImageWidth, mapping.ImageHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            var target = g.GetHdc();
            var screen = GetDC(IntPtr.Zero);
            try
            {
                SetStretchBltMode(target, HALFTONE);
                SetBrushOrgEx(target, 0, 0, IntPtr.Zero);
                if (!StretchBlt(target, 0, 0, mapping.ImageWidth, mapping.ImageHeight, screen, region.X, region.Y, region.Width, region.Height, SRCCOPY | CAPTUREBLT))
                    throw new InvalidOperationException($"Screen capture failed (error {Marshal.GetLastWin32Error()}). Is the workstation locked?");
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
                g.ReleaseHdc(target);
            }
        }

        using var ms = new MemoryStream(capacity: mapping.ImageWidth * mapping.ImageHeight / 4);
        if (request.Format == "png")
        {
            bitmap.Save(ms, ImageFormat.Png);
            return new Shot(ms.ToArray(), "image/png", mapping);
        }
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)request.Quality);
        bitmap.Save(ms, Jpeg, parameters);
        return new Shot(ms.ToArray(), "image/jpeg", mapping);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr dest, int dx, int dy, int dw, int dh, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
}
