using System.Runtime.InteropServices;
using ClaudeSkydive.Board;
using ClaudeSkydive.Direct;
using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Daemon;

/// <summary>Windows for the shared live pipeline: GDI frames and clips, Windows OCR, UI Automation events, mchook.dll direct input.</summary>
internal sealed class WindowsPlatform : IPlatform, IDisposable
{
    private const int COLORONCOLOR = 3;
    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    private Direct.WindowsDirect? _direct;

    public string Name => "Windows";
    public string AccessibilityName => "UI Automation";
    public List<RectPx> Monitors() => ScreenCapture.Monitors();
    public ClipImage Render(ClipPlan plan, string format, int quality) => Live.ClipRenderer.Render(plan, format, quality);
    public IScreenReader Screen { get; } = new Sight.GdiScreenReader();

    public byte[] Encode(byte[] bgr, int width, int height, bool png, int quality)
    {
        using var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        try
        {
            for (var y = 0; y < height; y++) Marshal.Copy(bgr, y * width * 3, data.Scan0 + y * data.Stride, width * 3);
        }
        finally { bmp.UnlockBits(data); }
        using var ms = new MemoryStream();
        if (png) bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        else
        {
            var jpeg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var p = new System.Drawing.Imaging.EncoderParameters(1);
            p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            bmp.Save(ms, jpeg, p);
        }
        return ms.ToArray();
    }

    public ITextReader? CreateTextReader(out string why) => Sight.WindowsOcr.TryCreate(out why);

    public IDisposable? WatchUi(Action<string, UiInfo> sink, out string why)
    {
        why = "";
        return new ClaudeSkydive.Uia.UiEventSource(sink);
    }

    public IDirectRoute? CreateDirect(out string why)
    {
        _direct = Direct.WindowsDirect.TryCreate(out why);
        return _direct is null ? null : new DirectInput(_direct);
    }

    public Frame? GrabFrame(long seq, int maxWidth)
    {
        var screen = Native.User32.VirtualScreen();
        if (screen.Width <= 0 || screen.Height <= 0) return null;
        var scale = Math.Max(1.0, (double)screen.Width / maxWidth);
        int w = (int)Math.Round(screen.Width / scale), h = (int)Math.Round(screen.Height / scale);

        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dib = CreateDIBSection(screenDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(memDc, dib);
        try
        {
            SetStretchBltMode(memDc, COLORONCOLOR); // fastest; change detection does not need smoothing
            if (!StretchBlt(memDc, 0, 0, w, h, screenDc, screen.X, screen.Y, screen.Width, screen.Height, SRCCOPY | CAPTUREBLT))
                return null; // locked workstation, secure desktop
            var bgra = new byte[w * h * 4];
            Marshal.Copy(bits, bgra, 0, bgra.Length);
            var bgr = new byte[w * h * 3];
            for (int i = 0, j = 0; i < bgra.Length; i += 4, j += 3) { bgr[j] = bgra[i]; bgr[j + 1] = bgra[i + 1]; bgr[j + 2] = bgra[i + 2]; }
            return new Frame(seq, DateTime.UtcNow, w, h, bgr, screen);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose() => _direct?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int bmiColors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr dest, int dx, int dy, int dw, int dh, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
}
