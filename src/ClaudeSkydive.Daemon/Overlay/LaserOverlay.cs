using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ClaudeSkydive.Host;

namespace ClaudeSkydive.Daemon.Overlay;

/// <summary>
/// The laser pointer on Windows: a click-through, always-on-top layered window that covers only what is
/// drawn (dot, trail, ink) and is redrawn with real per-pixel alpha, so the trail glows and fades.
/// Created on the UI thread; Show may be called from any thread.
/// </summary>
internal sealed class LaserOverlay : NativeWindow, ILaserOverlay, IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x8000000;
    private const int ULW_ALPHA = 2, SW_SHOWNOACTIVATE = 4, SW_HIDE = 0;
    private readonly Control _ui;
    private bool _visible;

    public LaserOverlay(Control ui)
    {
        _ui = ui;
        CreateHandle(new CreateParams
        {
            Caption = "claude-skydive laser",
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE,
        });
    }

    public void Show(LaserFrame frame)
    {
        if (_ui.IsDisposed) return;
        try { _ui.BeginInvoke(() => Draw(frame)); } catch (InvalidOperationException) { }
    }

    private void Draw(LaserFrame f)
    {
        if (f.IsEmpty)
        {
            if (_visible) { ShowWindow(Handle, SW_HIDE); _visible = false; }
            return;
        }
        // Only the area that has something in it: small windows redraw fast.
        var pts = f.Trail.Select(t => t.At).Concat(f.Ink.SelectMany(i => i.Points)).ToList();
        if (f.Dot is { } d) pts.Add(d);
        const int pad = 24;
        int x0 = pts.Min(p => p.X) - pad, y0 = pts.Min(p => p.Y) - pad, x1 = pts.Max(p => p.X) + pad, y1 = pts.Max(p => p.Y) + pad;
        int w = Math.Max(1, x1 - x0), h = Math.Max(1, y1 - y0);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            Point P(PointPx p) => new(p.X - x0, p.Y - y0);
            foreach (var (stroke, alpha) in f.Ink)
            {
                if (stroke.Count < 2) continue;
                using var glow = new Pen(Color.FromArgb((int)(70 * alpha), 255, 30, 30), 14) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                using var core = new Pen(Color.FromArgb((int)(235 * alpha), 255, 40, 40), 5) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                var line = stroke.Select(P).ToArray();
                g.DrawLines(glow, line);
                g.DrawLines(core, line);
            }
            for (var i = 1; i < f.Trail.Count; i++)
            {
                var (a, aa) = f.Trail[i - 1];
                var (b, ba) = f.Trail[i];
                var alpha = Math.Min(aa, ba);
                using var pen = new Pen(Color.FromArgb((int)(200 * alpha), 255, 35, 35), 2 + 9 * alpha) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, P(a), P(b));
            }
            if (f.Dot is { } dot)
            {
                var c = P(dot);
                using var halo = new SolidBrush(Color.FromArgb(90, 255, 30, 30));
                using var red = new SolidBrush(Color.FromArgb(255, 255, 30, 30));
                using var hot = new SolidBrush(Color.FromArgb(230, 255, 230, 230));
                g.FillEllipse(halo, c.X - 16, c.Y - 16, 32, 32);
                g.FillEllipse(red, c.X - 8, c.Y - 8, 16, 16);
                g.FillEllipse(hot, c.X - 3, c.Y - 3, 6, 6);
            }
        }
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { cx = w, cy = h };
            var pos = new POINT { x = x0, y = y0 };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
            if (!_visible) { ShowWindow(Handle, SW_SHOWNOACTIVATE); _visible = true; }
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public void Dispose() => DestroyHandle();

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
