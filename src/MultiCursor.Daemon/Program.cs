using MultiCursor.Daemon.Backends;
using MultiCursor.Daemon.Overlay;

namespace MultiCursor.Daemon;

/// <summary>
/// multicursord [--backend auto|driver|sendinput] [--cursors N] [--hide-markers-in-screenshots]
/// One per user session. Start it once; every agent's MCP server connects to it.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var single = new Mutex(true, @"Local\MultiCursorDaemon", out var first);
        if (!first)
        {
            MessageBox.Show("multi-cursor is already running (see the tray icon).", "multi-cursor");
            return 1;
        }

        string Arg(string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }
        var backendChoice = Arg("--backend", "auto");
        var cursors = int.TryParse(Arg("--cursors", "8"), out var n) ? Math.Clamp(n, 1, 16) : 8;
        var hideMarkers = args.Contains("--hide-markers-in-screenshots");

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        IInputBackend backend;
        DriverBackend? driver = null;
        if (backendChoice is "auto" or "driver")
        {
            driver = DriverBackend.TryOpen(out var why);
            Log.Info(driver is null ? $"Driver backend unavailable: {why}" : $"Driver backend: {why}");
            if (driver is null && backendChoice == "driver")
            {
                MessageBox.Show($"The driver backend was requested but is not available: {why}", "multi-cursor");
                return 2;
            }
        }
        backend = driver is not null ? driver : new SendInputBackend(cursors);

        using var arbiter = new Arbiter(backend);
        using var ui = new Control();
        ui.CreateControl();
        var context = new ApplicationContext();
        using var overlay = new OverlayManager(ui, arbiter, hideMarkers, () => context.ExitThread());
        using var control = new ControlWindow(arbiter);
        using var server = new DaemonServer(arbiter, ScreenCapture.Capture, ScreenCapture.Monitors, Log.Info, Log.Error);
        server.Start();

        Application.Run(context);
        Log.Info("Exiting.");
        driver?.Dispose();
        return 0;
    }
}
