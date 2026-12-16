using System.Drawing;

namespace ClaudeSkydive.Daemon.Overlay;

/// <summary>Keeps one marker per cursor in step with the arbiter, plus the tray icon.</summary>
internal sealed class OverlayManager : IDisposable
{
    private readonly Control _ui;
    private readonly Arbiter _arbiter;
    private readonly bool _hideFromCapture;
    private readonly Dictionary<int, CursorMarker> _markers = new();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _pauseItem;

    public OverlayManager(Control ui, Arbiter arbiter, bool hideFromCapture, Action exit)
    {
        _ui = ui;
        _arbiter = arbiter;
        _hideFromCapture = hideFromCapture;

        _pauseItem = new ToolStripMenuItem("Pause agents", null, (_, _) =>
        {
            if (_arbiter.PauseReason is null) _arbiter.Pause("paused from the tray menu");
            else _arbiter.Resume();
        });
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"Backend: {arbiter.Backend.Name} ({arbiter.Backend.MaxCursors} cursors)") { Enabled = false });
        menu.Items.Add(_pauseItem);
        menu.Items.Add("Emergency stop (Ctrl+Alt+Shift+X)", null, (_, _) => _arbiter.EmergencyStop("emergency stop from the tray menu"));
        menu.Items.Add("Open log", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); }
            catch { /* no handler for .log */ }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());
        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "claude-skydive", ContextMenuStrip = menu, Visible = true };

        arbiter.CursorsChanged += OnChanged;
    }

    private void OnChanged(IReadOnlyList<CursorInfo> cursors)
    {
        if (_ui.IsDisposed || !_ui.IsHandleCreated) return;
        _ui.BeginInvoke(() => Sync(cursors));
    }

    private void Sync(IReadOnlyList<CursorInfo> cursors)
    {
        foreach (var id in _markers.Keys.Except(cursors.Select(c => c.Id)).ToList())
        {
            _markers[id].Close();
            _markers.Remove(id);
        }
        foreach (var c in cursors)
        {
            if (!_markers.TryGetValue(c.Id, out var marker))
            {
                marker = new CursorMarker(c, _hideFromCapture);
                marker.Show();
                _markers[c.Id] = marker;
            }
            marker.Update(c);
        }
        var paused = _arbiter.PauseReason;
        _pauseItem.Text = paused is null ? "Pause agents (Ctrl+Alt+Shift+P)" : "Resume agents (Ctrl+Alt+Shift+P)";
        var text = $"claude-skydive: {cursors.Count} cursor(s){(paused is null ? "" : ", PAUSED")}";
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    public void Dispose()
    {
        _arbiter.CursorsChanged -= OnChanged;
        foreach (var m in _markers.Values) m.Close();
        _tray.Visible = false;
        _tray.Dispose();
    }
}
