using System.Text.Json.Nodes;

using ClaudeSkydive.Host;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// skydived (macOS) [--selftest] [--backend auto|driver|coregraphics] [--cursors N] [--hands N] [--fps N] [--live-dir DIR] [--laya DIR] [--no-laya]
///                  [--no-live] [--input auto|direct|access|real] [--no-access] [--hide-markers-in-screenshots]
///                  [--gestures]                     take webcam gestures from another device (prints the pairing code)
///                  [--gestures-relay wss://...]   ...and through the Cloudflare relay (saved in gestures.json)
/// skydived --gestures-send host[:port] | wss://relay --code CODE [--gaze]  the webcam end: send this Mac's hand gestures to that machine
///                                                                   (--gaze: link to the rokid-spatial glasses app; the hand drives the
///                                                                   pointer and the head only moves the display. --head-aim: the head aims too)
/// skydived --head-track [port]                                       local only: webcam head pose to rokid-spatial (127.0.0.1:7314)
/// ... --app                                         run by the glasses app: live while it holds stdin, take its settings there
///                  [--voice]                        hold the talk key (fn), talk, let go: typed where you are (NVIDIA speech, voice.json)
/// skydived --gestures-send ... --voice             ...and what you say on this Mac is typed on that machine
/// skydived --voice-send host[:port] | wss://relay --code CODE   voice only: talk on this Mac, typed on that machine
/// skydived --voice-check                            record a few seconds and see which way of reaching NVIDIA's speech works here
/// skydived --gesture-code                           print this machine's pairing code
/// One per user. Needs Accessibility, Screen Recording and Input Monitoring for its app (or the
/// terminal it runs in): it asks on first start and says plainly which are missing.
/// </summary>
internal static class Program
{
    private static Sd.TapCallback? _tap; // kept alive while native code holds it

    private static int Main(string[] args)
    {
        Log.Echo = true;
        if (args.Length == 2 && args[0] == "--register-desktop") return RegisterDesktop(args[1]);
        if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("This is the macOS daemon; on Windows run the Windows one."); return 2; }
        try { Sd.sd_version(); }
        catch (DllNotFoundException) { Console.Error.WriteLine("libskydive.dylib is missing next to skydived (build it with native/mac/build.sh)."); return 2; }
        var app = args.Contains("--app");
        if (Arg("--gestures-send", "") is { Length: > 0 } target)
            return GestureServer.Run(target, Code(target), Arg("--name", Environment.MachineName), !args.Contains("--no-mirror"),
                Arg("--relay-token", Environment.GetEnvironmentVariable("SKYDIVE_RELAY_TOKEN") ?? "") is { Length: > 0 } rt ? rt : null, args.Contains("--laser"), GazePort(), args.Contains("--head-aim"), app, args.Contains("--voice"));
        if (args.Contains("--head-track"))
        {
            var hi = Array.IndexOf(args, "--head-track");
            var hp = hi + 1 < args.Length && int.TryParse(args[hi + 1], out var hv) && hv is > 0 and < 65536 ? hv : Gestures.HeadLink.DefaultPort;
            return HeadTrackServer.Run(hp);
        }
        if (Arg("--voice-send", "") is { Length: > 0 } voiceTarget)
            return VoiceSend(voiceTarget, Arg("--code", ""), Arg("--name", Environment.MachineName), Arg("--relay-token", "") is { Length: > 0 } vrt ? vrt : null);
        if (args.Contains("--gesture-code")) { Console.WriteLine(GestureSettings.LoadOrCreate().Code); return 0; }
        if (args.Contains("--voice-check"))
            return VoiceCheck.RunAsync(new MacMicrophone(), Console.WriteLine).GetAwaiter().GetResult();
        if (args.Contains("--version")) { Console.WriteLine($"claude-skydive for macOS, helper v{Sd.sd_version()}"); return 0; }

        // --gaze turns on look and pinch (glasses app on this Mac); an optional number after it is the port.
        int GazePort()
        {
            var i = Array.IndexOf(args, "--gaze");
            if (i < 0) return 0;
            return i + 1 < args.Length && int.TryParse(args[i + 1], out var p) && p is > 0 and < 65536 ? p : Gestures.GazeLink.DefaultGazePort;
        }

        // The code as given, or from the environment (so it is not in the process list); this Mac's own for itself.
        string Code(string to) => Arg("--code", Environment.GetEnvironmentVariable("SKYDIVE_CODE") ?? "") is { Length: > 0 } c ? c
            : to is "127.0.0.1" or "localhost" ? GestureSettings.LoadOrCreate().Code ?? "" : "";

        string Arg(string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        // Ask for what macOS guards, once; then say plainly what is still missing.
        var ax = Sd.sd_ax_trusted(prompt: 1) == 1;
        var screen = Sd.sd_screen_access(request: 1) == 1;
        if (!ax) Log.Error("Accessibility is off for this app: hands cannot act and controls cannot be read. System Settings > Privacy & Security > Accessibility.");
        if (!screen) Log.Error("Screen Recording is off for this app: the eyes see nothing. System Settings > Privacy & Security > Screen Recording.");
        if (args.Contains("--selftest")) return MacSelfTest.Run();

        // Started by the glasses app, the one before may still be closing: give it a moment.
        var single0 = SingleInstance();
        for (var i = 0; single0 is null && app && i < 100; i++) { Thread.Sleep(100); single0 = SingleInstance(); }
        using var single = single0;
        if (single is null) { Console.Error.WriteLine("claude-skydive is already running."); return 1; }

        var cursors = int.TryParse(Arg("--cursors", "8"), out var n) ? Math.Clamp(n, 1, 16) : 8;
        // A virtual mouse per cursor through the driver when it is installed; else synthetic events.
        var backendChoice = Arg("--backend", "auto");
        IInputBackend backend;
        MacDriverInput? driver = null;
        if (backendChoice is "auto" or "driver")
        {
            driver = MacDriverInput.TryOpen(cursors, out var why);
            Log.Info(driver is null ? $"Driver backend unavailable: {why}" : $"Driver backend: {why}");
            if (driver is null && backendChoice == "driver") { Console.Error.WriteLine($"The driver backend was asked for but is not available: {why}"); return 2; }
        }
        backend = driver is not null ? driver : new MacRealInput(cursors);
        using var arbiter = new Arbiter(backend);
        if (!args.Contains("--no-access")) arbiter.Access = new ClaudeSkydive.Access.AccessInput(new MacAccessibility());
        if (args.Contains("--hide-markers-in-screenshots")) Sd.sd_capture_exclude_self(1);

        // Markers, a person at the mouse, and the hotkeys (ctrl+option+shift+P pause, +X stop).
        // Idle hands ("hand N") are hidden: a hand's marker shows only while it acts, has work queued or holds
        // a button, and for a short linger after, so it does not flicker between steps.
        var lastBusy = new System.Collections.Concurrent.ConcurrentDictionary<int, DateTime>();
        IReadOnlyList<CursorInfo> lastList = Array.Empty<CursorInfo>();
        var linger = TimeSpan.FromSeconds(2);
        void PushMarkers(IReadOnlyList<CursorInfo> list)
        {
            lastList = list;
            var now = DateTime.UtcNow;
            var shown = list.Where(c =>
            {
                if (!c.Name.StartsWith("hand ", StringComparison.Ordinal)) return true;
                if (c.Acting || c.Queued > 0 || c.Held != default) { lastBusy[c.Id] = now; return true; }
                return lastBusy.TryGetValue(c.Id, out var t) && now - t < linger;
            });
            Sd.sd_overlay(new JsonArray(shown.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["name"] = c.Name, ["color"] = c.Color, ["x"] = c.Position.X, ["y"] = c.Position.Y, ["acting"] = c.Acting,
            }).ToArray()).ToJsonString());
        }
        arbiter.CursorsChanged += PushMarkers;
        // Re-check after lingers run out (no cursor event fires when a hand simply goes quiet).
        using var markerTimer = new System.Threading.Timer(_ =>
        {
            var now = DateTime.UtcNow;
            if (lastBusy.Values.Any(t => now - t >= linger && now - t < linger + TimeSpan.FromSeconds(1))) PushMarkers(lastList);
        }, null, 500, 500);
        _tap = what =>
        {
            if (what == 1) arbiter.NotifyHumanInput();
            else if (what == 2)
            {
                if (arbiter.PauseReason is null) arbiter.Pause("paused from the keyboard (ctrl+option+shift+P resumes)");
                else arbiter.Resume();
            }
            else if (what == 3) arbiter.EmergencyStop("emergency stop from the keyboard (ctrl+option+shift+P resumes)");
        };
        // With the driver, agents' mice are real devices: the HID watch tells them from a person's, by vendor id.
        if (Sd.sd_tap(_tap, Sd.Marker, ignoreMouse: driver is null ? 0 : 1) == 0) Log.Error($"Agents will not pause for a person, and the hotkeys are off: {Sd.LastError}.");
        if (driver is not null) Sd.sd_hid_watch(_tap, MacDriverInput.Vendor);

        using var server = new DaemonServer(arbiter, MacPlatform.Capture, Sd.Displays, Log.Info, Log.Error);
        var platform = new MacPlatform();
        LivePipeline? pipeline = null;
        if (!args.Contains("--no-live"))
        {
            var hands = int.TryParse(Arg("--hands", "4"), out var h) ? Math.Clamp(h, 1, cursors - 1) : 4;
            var fps = int.TryParse(Arg("--fps", "15"), out var f) ? f : 15;
            var folder = Arg("--live-dir", Path.Combine(DaemonInfo.Directory, "live"));
            var input = Arg("--input", "auto").ToLowerInvariant() switch
            {
                "real" => InputRoute.Real, "direct" => InputRoute.Direct, "access" => InputRoute.Access, _ => InputRoute.Auto,
            };
            pipeline = new LivePipeline(arbiter, new LiveOptions(hands, fps, folder, Arg("--laya", "") is { Length: > 0 } l ? l : null, !args.Contains("--no-laya"), input,
                // Run by the glasses app for the hand alone: no screenshots unless an agent connects and looks.
                app ? TimeSpan.FromSeconds(30) : null), platform);
            server.Live = pipeline.Services;
        }
        server.Start();
        // Gestures from another device (a webcam on another machine): only when asked for.
        GestureReceiver? gestures = null;
        if (args.Contains("--gestures"))
        {
            var gs = GestureSettings.LoadOrCreate();
            if (Arg("--gestures-relay", "") is { Length: > 0 } relay) { gs.Relay = relay; gs.Save(); }
            gestures = new GestureReceiver(arbiter, pipeline?.Hub, Sd.Displays, gs, new MacLaserOverlay());
            gestures.Start();
            Console.WriteLine($"Gestures: listening on port {gs.Port}. Pairing code: {gs.Code}");
        }
        // Voice: hold the talk key, talk, let go - typed here, as you.
        VoiceTyper? typer = null;
        Voice.Dictation? dictation = null;
        // The caption also carries Claude's short messages to you (tell_user), voice on or not.
        if (pipeline is not null) pipeline.Services.Tell = new CaptionTeller(new MacCaption(), () => dictation?.Active == true).Tell;
        if (args.Contains("--voice"))
        {
            typer = new VoiceTyper(arbiter);
            var ear = pipeline is null ? null : new ClaudeEar(pipeline.Hub, () => arbiter.RealPointer);
            dictation = MacVoiceSetup.Start(typer.Type, "where you are", ear is null ? null : text => ear.Hear(text), ClaudeApp.Send);
        }
        Log.Info($"claude-skydive for macOS: {backend.VirtualScreen} ({Sd.Displays().Count} display(s)); accessibility {(ax ? "on" : "OFF")}, screen recording {(screen ? "on" : "OFF")}.");

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Sd.sd_stop(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Sd.sd_stop();
        if (app) AppLink.Read(_ => { }, () => Sd.sd_stop());
        Sd.sd_run(); // the main thread runs the app (markers) until stopped
        dictation?.Dispose();
        typer?.Dispose();
        gestures?.Dispose();
        pipeline?.Dispose();
        driver?.Dispose();
        Log.Info("Exiting.");
        return 0;
    }

    /// <summary>Voice only: talk on this Mac, typed on the paired machine (its skydived runs with --gestures).</summary>
    private static int VoiceSend(string target, string code, string device, string? relayToken)
    {
        var (host, port) = Gestures.GestureRelay.IsRelay(target) ? (target, 0)
            : target.LastIndexOf(':') is var i and > 0 && int.TryParse(target[(i + 1)..], out var p) ? (target[..i], p) : (target, Gestures.GestureLink.DefaultPort);
        using var sender = new Gestures.GestureSender(host, port, code, device, relayToken);
        sender.Said += m => Console.WriteLine($"link: {m}");
        async Task Send(System.Text.Json.Nodes.JsonObject m)
        {
            if (!await sender.SendMessageAsync(m, default).ConfigureAwait(false))
                throw new InvalidOperationException($"the other machine cannot be reached ({sender.Status})");
        }
        using var dictation = MacVoiceSetup.Start(text => Send(VoiceMessages.Text(text)), $"on {target}", text => Send(VoiceMessages.ToClaude(text)));
        if (dictation is null) return 2;
        _ = sender.SendMessageAsync(new JsonObject { ["t"] = "hello" }, default); // connect now, not on the first word
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Sd.sd_stop(); };
        Sd.sd_run();
        return 0;
    }

    /// <summary>Add the MCP server to Claude Desktop's config (claude_desktop_config.json), keeping everything else.</summary>
    private static int RegisterDesktop(string mcpExe)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Claude");
        if (!Directory.Exists(dir)) { Console.WriteLine("Claude Desktop is not installed; skipped."); return 0; }
        var path = Path.Combine(dir, "claude_desktop_config.json");
        var cfg = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
        if (cfg["mcpServers"] is not JsonObject servers) cfg["mcpServers"] = servers = new JsonObject();
        servers["claude-skydive"] = new JsonObject { ["command"] = mcpExe };
        File.WriteAllText(path, cfg.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Registered with Claude Desktop ({path}). Restart Claude Desktop to load it.");
        return 0;
    }

    /// <summary>An exclusive lock on a file in the daemon folder: one daemon per user.</summary>
    private static FileStream? SingleInstance()
    {
        try
        {
            Directory.CreateDirectory(DaemonInfo.Directory);
            return new FileStream(Path.Combine(DaemonInfo.Directory, "daemon.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return null; }
    }
}
