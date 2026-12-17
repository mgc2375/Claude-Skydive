using System.Diagnostics;
using System.Runtime.InteropServices;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Daemon.Live;

/// <summary>
/// The eyes' camera: grabs a small copy of the whole desktop many times a second with one GDI
/// StretchBlt (no full-resolution copy) and feeds it to the perception hub.
/// </summary>
internal sealed class FrameGrabber : IDisposable
{
    private const int COLORONCOLOR = 3;
    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    private readonly PerceptionHub _hub;
    private readonly int _fps, _maxWidth;
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _seq;

    public FrameGrabber(PerceptionHub hub, int fps, int maxWidth = 960)
    {
        _hub = hub;
        _fps = Math.Clamp(fps, 1, 60);
        _maxWidth = maxWidth;
        _thread = new Thread(Run) { IsBackground = true, Name = "claude-skydive eyes", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public double LastGrabMs { get; private set; }

    private void Run()
    {
        var period = TimeSpan.FromSeconds(1.0 / _fps);
        var sw = Stopwatch.StartNew();
        while (!_stop)
        {
            var start = sw.Elapsed;
            try
            {
                var frame = Grab();
                if (frame is not null) _hub.AddFrame(frame);
                _hub.Tick();
            }
            catch (Exception ex) { Log.Error($"frame grab: {ex.Message}"); Thread.Sleep(500); }
            LastGrabMs = (sw.Elapsed - start).TotalMilliseconds;
            var rest = period - (sw.Elapsed - start);
            if (rest > TimeSpan.Zero) Thread.Sleep(rest);
        }
    }

    private Frame? Grab()
    {
        var screen = Native.User32.VirtualScreen();
        if (screen.Width <= 0 || screen.Height <= 0) return null;
        var scale = Math.Max(1.0, (double)screen.Width / _maxWidth);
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
            return new Frame(Interlocked.Increment(ref _seq), DateTime.UtcNow, w, h, bgr, screen);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(2));
    }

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
