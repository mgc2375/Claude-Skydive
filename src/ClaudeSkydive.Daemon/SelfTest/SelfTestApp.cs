using System.Drawing;
using System.Text.Json;

namespace ClaudeSkydive.Daemon.SelfTest;

/// <summary>
/// The window the self-test drives, run as a separate process (direct input never targets its own
/// process). Ordinary Windows controls: two trackbars (native drag-with-capture code), two text
/// boxes (native EDIT controls), a label to read. Every 100 ms it writes where its controls are and
/// what they hold to a JSON file the test reads.
/// </summary>
internal sealed class SelfTestApp : Form
{
    private readonly string _report;
    private readonly TrackBar _a = new() { Minimum = 0, Maximum = 100, Value = 10, TickStyle = TickStyle.None, Width = 600 };
    private readonly TrackBar _b = new() { Minimum = 0, Maximum = 100, Value = 90, TickStyle = TickStyle.None, Width = 600 };
    private readonly TextBox _t1 = new() { Width = 600, Font = new Font("Segoe UI", 14) };
    private readonly TextBox _t2 = new() { Width = 600, Font = new Font("Segoe UI", 14) };
    private readonly Label _label = new() { Text = "CLAUDE SKYDIVE SELF TEST", AutoSize = true, Font = new Font("Segoe UI", 20, FontStyle.Bold) };
    private readonly Button _button = new() { Text = "Press me", Width = 200, Height = 40 };
    private int _presses;

    public SelfTestApp(string report)
    {
        _report = report;
        Text = "claude-skydive self test";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(100, 100);
        ClientSize = new Size(700, 420);
        TopMost = true;
        var y = 10;
        foreach (Control c in new Control[] { _label, _a, _b, _t1, _t2, _button })
        {
            c.Location = new Point(20, y);
            Controls.Add(c);
            y += c is TrackBar ? 60 : c is Label ? 60 : 55;
        }
        _button.Click += (_, _) => _presses++;
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) => Write();
        timer.Start();
    }

    private object Rect(Control c)
    {
        var r = c.RectangleToScreen(c.ClientRectangle);
        return new { x = r.X, y = r.Y, w = r.Width, h = r.Height };
    }

    private void Write()
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                a = new { rect = Rect(_a), value = _a.Value }, b = new { rect = Rect(_b), value = _b.Value },
                t1 = new { rect = Rect(_t1), text = _t1.Text }, t2 = new { rect = Rect(_t2), text = _t2.Text },
                label = new { rect = Rect(_label), text = _label.Text }, button = new { rect = Rect(_button), presses = _presses },
            });
            File.WriteAllText(_report + ".tmp", json);
            File.Move(_report + ".tmp", _report, overwrite: true);
        }
        catch { /* next tick */ }
    }
}
