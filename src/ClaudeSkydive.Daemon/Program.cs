using ClaudeSkydive.Daemon.Backends;
using ClaudeSkydive.Daemon.Overlay;

namespace ClaudeSkydive.Daemon;

/// <summary>
/// skydived --selftest     check everything Windows-only on this PC and report PASS/FAIL
/// skydived [--backend auto|driver|sendinput] [--cursors N] [--hide-markers-in-screenshots]
///              [--hands N] [--fps N] [--live-dir DIR] [--laya DIR] [--no-laya] [--no-live]
///              [--input auto|direct|concurrent|access|real]   how hands' clicks reach apps (default auto)
///              [--no-access]   do not use the apps' accessibility layer (UI Automation)
///              [--gestures]    take webcam gestures from another device (pairing code: skydived --gesture-code)
///              [--gestures-relay wss://...]   ...also through the Cloudflare relay (saved in gestures.json)
///              [--voice]       hold the talk key (right ctrl), talk, let go: typed where you are (NVIDIA speech, voice.json)
/// skydived --voice-check  record a few seconds and see which way of reaching NVIDIA's speech works here
/// One per user session. Start it once; every agent's MCP server connects to it.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--selftest-app")
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.Run(new SelfTest.SelfTestApp(args[1]));
            return 0;
        }
        if (args.Contains("--gesture-code"))
        {
            AttachConsole(-1);
            var code = Host.GestureSettings.LoadOrCreate().Code;
            Console.WriteLine(code);
            MessageBox.Show($"Pairing code for webcam gestures: {code}\n\nOn the Mac with the camera:\n  skydived --gestures-send {Environment.MachineName} --code {code}", "claude-skydive");
            return 0;
        }
        if (args.Contains("--voice-check"))
        {
            AttachConsole(-1);
            var lines = new List<string>();
            var code = Host.VoiceCheck.RunAsync(new Voice.WindowsMicrophone(), l => { Console.WriteLine(l); lines.Add(l); }).GetAwaiter().GetResult();
            MessageBox.Show(string.Join("\n", lines), "claude-skydive voice check");
            return code;
        }
        if (args.Contains("--selftest"))
        {
            TimeBeginPeriod(1);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            try { return SelfTest.SelfTest.Run(); }
            finally { TimeEndPeriod(1); }
        }
        using var single = new Mutex(true, @"Local\ClaudeSkydiveDaemon", out var first);
        if (!first)
        {
            MessageBox.Show("claude-skydive is already running (see the tray icon).", "claude-skydive");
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
        var live = !args.Contains("--no-live");

        // Windows rounds sleeps up to its timer tick (often 15.6 ms). 1 ms resolution while the daemon
        // runs makes every short pause (click hold, drag step, settle) take what it says.
        TimeBeginPeriod(1);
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
                MessageBox.Show($"The driver backend was requested but is not available: {why}", "claude-skydive");
                return 2;
            }
        }
        backend = driver is not null ? driver : new SendInputBackend(cursors);

        using var arbiter = new Arbiter(backend);
        // The apps' accessibility layer: ui actions, element targets, and the fallback for windows
        // that will not take direct input. A dependency of everything above, not a replacement for it.
        if (!args.Contains("--no-access"))
        {
            try
            {
                arbiter.Access = new ClaudeSkydive.Access.AccessInput(new ClaudeSkydive.Uia.WindowsAccessibility());
                Log.Info("Accessibility layer: UI Automation.");
            }
            catch (Exception ex) { Log.Error($"Accessibility layer unavailable: {ex.Message}"); }
        }
        using var ui = new Control();
        ui.CreateControl();
        var context = new ApplicationContext();
        using var overlay = new OverlayManager(ui, arbiter, hideMarkers, () => context.ExitThread());
        using var control = new ControlWindow(arbiter);
        using var server = new DaemonServer(arbiter, ScreenCapture.Capture, ScreenCapture.Monitors, Log.Info, Log.Error);
        using var platform = new WindowsPlatform();
        Host.LivePipeline? pipeline = null;
        if (live)
        {
            var defaultHands = Math.Min(4, Math.Max(1, backend.MaxCursors - 1));
            var hands = int.TryParse(Arg("--hands", defaultHands.ToString()), out var h) ? Math.Clamp(h, 1, Math.Max(1, backend.MaxCursors - 1)) : defaultHands;
            var fps = int.TryParse(Arg("--fps", "15"), out var f) ? f : 15;
            var folder = Arg("--live-dir", Path.Combine(DaemonInfo.Directory, "live"));
            var input = Arg("--input", "auto").ToLowerInvariant() switch
            {
                "real" => InputRoute.Real, "direct" => InputRoute.Direct, "concurrent" => InputRoute.Concurrent, "access" => InputRoute.Access, _ => InputRoute.Auto,
            };
            pipeline = new Host.LivePipeline(arbiter, new Host.LiveOptions(hands, fps, folder, Arg("--laya", "") is { Length: > 0 } l ? l : null, !args.Contains("--no-laya"), input), platform);
            server.Live = pipeline.Services;
        }
        server.Start();
        // Webcam gestures from another device (the Mac with the camera): only when asked for.
        Host.GestureReceiver? gestures = null;
        if (args.Contains("--gestures"))
        {
            try
            {
                var gs = Host.GestureSettings.LoadOrCreate();
                if (Arg("--gestures-relay", "") is { Length: > 0 } relay) { gs.Relay = relay; gs.Save(); }
                gestures = new Host.GestureReceiver(arbiter, pipeline?.Hub, ScreenCapture.Monitors, gs, new Overlay.LaserOverlay(ui));
                gestures.Start();
            }
            catch (Exception ex) { Log.Error($"Gestures could not start: {ex.Message}"); }
        }

        // Voice dictation: hold the talk key, talk, let go - typed at the keyboard focus, as you.
        Host.VoiceTyper? typer = null;
        ClaudeSkydive.Voice.Dictation? dictation = null;
        Voice.WindowsTalkKey? talkKey = null;
        // The caption also carries Claude's short messages to you (tell_user), voice on or not.
        var caption = new Voice.WindowsCaption(ui);
        if (pipeline is not null) pipeline.Services.Tell = new Host.CaptionTeller(caption, () => dictation?.Active == true).Tell;
        if (args.Contains("--voice"))
        {
            try
            {
                var vo = ClaudeSkydive.Voice.VoiceOptions.Load();
                typer = new Host.VoiceTyper(arbiter);
                // "Claude, ..." goes to the agents (with the live pipeline on); everything else is typed.
                var ear = pipeline is null ? null : new Host.ClaudeEar(pipeline.Hub, () => arbiter.RealPointer);
                dictation = Host.VoiceHost.Create(vo, new Voice.WindowsMicrophone(), caption, typer.Type, out var why,
                    ear is null ? null : text => ear.Hear(text));
                if (dictation is null) Log.Error($"Voice is off: {why}.");
                else
                {
                    var key = vo.Key ?? Host.VoiceHost.DefaultKey;
                    talkKey = new Voice.WindowsTalkKey(key, dictation); // on the UI thread: it pumps the hook's messages
                    Log.Info($"Voice: hold {key} and talk; let go and it is typed where you are. Mode {vo.Mode} (NVIDIA: live nemotron-asr-streaming, fallback parakeet-ctc-1.1b).");
                }
            }
            catch (Exception ex) { Log.Error($"Voice could not start: {ex.Message}"); }
        }

        Application.Run(context);
        talkKey?.Dispose();
        dictation?.Dispose();
        typer?.Dispose();
        gestures?.Dispose();
        pipeline?.Dispose();
        Log.Info("Exiting.");
        driver?.Dispose();
        TimeEndPeriod(1);
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);
}
