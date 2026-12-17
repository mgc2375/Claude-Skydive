using System.Drawing;
using System.Drawing.Drawing2D;
using static ClaudeSkydive.Daemon.Native.User32;

namespace ClaudeSkydive.Daemon.Overlay;

/// <summary>
/// One agent's cursor on screen: an arrow in its colour with its name. Click-through, never
/// takes focus, always on top. Its tip is the cursor's exact position.
/// </summary>
internal sealed class CursorMarker : Form
{
    private CursorInfo _info;
    private readonly bool _hideFromCapture;

    public CursorMarker(CursorInfo info, bool hideFromCapture)
    {
        _info = info;
        _hideFromCapture = hideFromCapture;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
        Size = new Size(240, 44);
        Font = new Font("Segoe UI", 9f, FontStyle.Bold);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_hideFromCapture) SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    public void Update(CursorInfo info)
    {
        _info = info;
        // Re-assert topmost on every move: other always-on-top windows can come and go.
        SetWindowPos(Handle, HWND_TOPMOST, info.Position.X, info.Position.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None; // anti-aliasing would leave magenta fringes
        var colour = ColorTranslator.FromHtml(_info.Color);
        var arrow = new Point[] { new(0, 0), new(0, 20), new(5, 15), new(9, 23), new(12, 22), new(8, 14), new(15, 14) };
        using (var fill = new SolidBrush(colour)) g.FillPolygon(fill, arrow);
        using (var outline = new Pen(_info.Acting ? Color.Black : Color.White, _info.Acting ? 2 : 1)) g.DrawPolygon(outline, arrow);

        var label = _info.Name;
        if (_info.Held != Buttons.None) label += $"  [{_info.Held} held]";
        if (_info.Queued > 0) label += $"  +{_info.Queued}";
        var size = g.MeasureString(label, Font);
        var box = new Rectangle(16, 18, (int)size.Width + 10, (int)size.Height + 4);
        using (var bg = new SolidBrush(colour)) g.FillRectangle(bg, box);
        using (var border = new Pen(Color.White)) g.DrawRectangle(border, box);
        g.DrawString(label, Font, Brushes.White, box.X + 5, box.Y + 2);
    }
}
