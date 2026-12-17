using System.Diagnostics;
using System.Runtime.InteropServices;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// skydived --gestures-send host[:port] | wss://relay --code XXXXX-XXXXX [--relay-token T] [--name this-mac] [--no-mirror] [--gaze [port]] [--voice]
/// The webcam end: camera -> hand tracking -> gestures -> the encrypted link to the machine being
/// controlled (its skydived runs with --gestures and shows the pairing code). Runs until Ctrl+C.
/// </summary>
internal static class GestureServer
{
    private static Sd.FrameCallback? _frames; // kept alive while the camera holds it

    public static int Run(string target, string code, string device, bool mirror, string? relayToken, bool laser = false, int gazePort = 0, bool voice = false)
    {
        var (host, port) = GestureRelay.IsRelay(target) ? (target, 0)
            : target.LastIndexOf(':') is var i and > 0 && int.TryParse(target[(i + 1)..], out var p) ? (target[..i], p) : (target, GestureLink.DefaultPort);
        Console.WriteLine($"Webcam gestures -> {(port == 0 ? $"the relay {host}" : $"{host}:{port}")} as '{device}'.");
        string models;
        try { models = HandModels.EnsureAsync(m => Console.WriteLine(m), default).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine($"The hand models could not be fetched: {ex.Message}"); return 2; }
        using var tracker = new HandTracker(Path.Combine(models, HandModels.Palm), Path.Combine(models, HandModels.Hand));
        var recognizer = new GestureRecognizer { Mirror = mirror, Laser = laser };
        using var sender = new GestureSender(host, port, code, device, relayToken);
        sender.Said += m => Console.WriteLine($"link: {m}");
        // Look and pinch: the glasses app on this Mac reports where the head points on the PC's picture.
        using var gaze = gazePort > 0 ? new GazeLink(gazePort) : null;
        var look = gaze is null ? null : new LookAndPinch();
        if (gaze is not null) Console.WriteLine($"Look and pinch: gaze on 127.0.0.1:{gaze.Port}; your head aims, your hand fine-tunes and clicks.");

        // Holo mode (with the glasses app): the Revit model comes over the same link and is handled on the Mac.
        using var holo = gaze is null ? null : new HoloLocal();
        var holoOn = false;     // as the camera loop runs it
        var holoWanted = 0;     // as the glasses app asked (set from the link's thread)
        var holoGestures = new HoloGestures { Mirror = mirror };
        if (holo is not null)
        {
            holo.Said += m => Console.WriteLine($"holo: {m}");
            holo.Received += m =>
            {
                switch (m["t"]?.GetValue<string>())
                {
                    case "holo":
                        var on = m["on"]?.GetValue<bool>() ?? false;
                        Volatile.Write(ref holoWanted, on ? 1 : 0);
                        Console.WriteLine(on ? "holo: on - your hands now turn the model; palm and fist still pause and stop the agents" : "holo: off - back to the window");
                        _ = sender.SendMessageAsync(m, default);
                        break;
                    case "holo-select":
                        _ = sender.SendMessageAsync(m, default);
                        break;
                }
            };
            holo.ClientGone += () =>
            {
                if (Volatile.Read(ref holoWanted) == 0) return;
                Volatile.Write(ref holoWanted, 0);
                _ = sender.SendMessageAsync(new System.Text.Json.Nodes.JsonObject { ["t"] = "holo", ["on"] = false }, default);
            };
            sender.Message += m => { if (HoloBridgeMessages.IsHolo(m)) _ = holo.SendAsync(m); };
            // The PC's side may have restarted: ask again for the stream.
            sender.Connected += () => { if (Volatile.Read(ref holoWanted) == 1) _ = sender.SendMessageAsync(new System.Text.Json.Nodes.JsonObject { ["t"] = "holo", ["on"] = true, ["max_tris"] = 2_000_000 }, default); };
            holo.Start();
            Console.WriteLine($"Holo mode: glasses app link on 127.0.0.1:{holo.Port}; both hands two-fingers-up (held) switches window <-> holo.");
        }

        // The newest frame only: tracking always works on what the camera sees now.
        CameraFrame? latest = null;
        var ready = new SemaphoreSlim(0, 1);
        _frames = (ptr, w, h, stride) =>
        {
            var buf = new byte[stride * h];
            Marshal.Copy(ptr, buf, 0, buf.Length);
            Interlocked.Exchange(ref latest, new CameraFrame(buf, w, h, stride, DateTime.UtcNow));
            if (ready.CurrentCount == 0) try { ready.Release(); } catch (SemaphoreFullException) { }
        };
        if (Sd.sd_camera_start(640, 480, _frames) != 0) { Console.Error.WriteLine($"Camera: {Sd.LastError}"); return 2; }
        Console.WriteLine($"Camera on; tracking on {tracker.Device}. Show your hand. Ctrl+C to stop.");
        Console.WriteLine("  knuckles move the pointer | pinch thumb+index: click / drag | thumb+middle: right click");
        Console.WriteLine("  two fingers up, move up/down: scroll | open palm (hold): pause agents | fist (hold): stop");
        Console.WriteLine("  point with your index and hold still: show Claude what you mean");
        Console.WriteLine($"  rock sign (index + pinky up), held: laser pointer {(laser ? "off" : "on")} - fingertip is the laser, pinch draws");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        // Voice: hold the talk key on this Mac, and what you say is typed on the PC.
        async Task Send(System.Text.Json.Nodes.JsonObject m)
        {
            if (!await sender.SendMessageAsync(m, default).ConfigureAwait(false))
                throw new InvalidOperationException($"the other machine cannot be reached ({sender.Status})");
        }
        using var dictation = voice
            ? MacVoiceSetup.Start(text => Send(Host.VoiceMessages.Text(text)), "on the other machine", text => Send(Host.VoiceMessages.ToClaude(text)))
            : null;
        void Loop()
        {
            var frames = 0;
            var sw = Stopwatch.StartNew();
            var trackMs = 0.0;
            var lastPose = "";
            while (!stop.IsCancellationRequested)
            {
                try { ready.Wait(stop.Token); } catch (OperationCanceledException) { break; }
                var f = Interlocked.Exchange(ref latest, null);
                if (f is null) continue;
                var t0 = Stopwatch.GetTimestamp();
                if (holo is not null && (Volatile.Read(ref holoWanted) == 1) != holoOn)
                {
                    holoOn = !holoOn;
                    if (holoOn)
                    {
                        // Into holo: let go of anything the hand holds on the PC first.
                        IReadOnlyList<GestureEvent> release = recognizer.Next(null, 640, 480);
                        if (look is not null) release = look.Map(release, -1, -1, null, DateTime.UtcNow);
                        sender.SendAsync(release, stop.Token).GetAwaiter().GetResult();
                    }
                }
                // Two hands when holo mode is possible (two-handed gestures); the first one also drives the pointer.
                var hands = holo is null ? (tracker.Track(f) is { } one ? new[] { one } : Array.Empty<Hand>()) : tracker.TrackAll(f, 2);
                var hand = hands.Count > 0 ? hands[0] : null;
                trackMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                IReadOnlyList<GestureEvent> events = recognizer.Next(hand, f.Width, f.Height);
                if (holo is not null)
                {
                    var hg = holoGestures.Next(hands, f.Width, f.Height);
                    if (holoOn)
                    {
                        if (hg.Count > 0) _ = holo.SendAsync(HoloGestures.ToMessage(hg));
                        // In holo the hands work the model, not the PC: only pause and stop still go across.
                        events = events.Where(e => e.Kind is GestureKind.Pause or GestureKind.Stop).ToList();
                    }
                    else if (hg.Any(g => g.Kind == "toggle")) _ = holo.SendAsync(HoloGestures.ToMessage(new[] { new HoloGesture("toggle") }));
                }
                if (!holoOn && look is not null && gaze is not null)
                {
                    events = look.Map(events, recognizer.LastX, recognizer.LastY, gaze.Latest, DateTime.UtcNow);
                    if (look.HasPointer && hand is not null) gaze.SendAim(look.Pointer.X, look.Pointer.Y, look.State);
                }
                if (events.Count > 0) sender.SendAsync(events, stop.Token).GetAwaiter().GetResult();
                foreach (var e in events.Where(e => e.Kind != GestureKind.Move)) Console.WriteLine($"  {e.Describe}");
                var pose = hand is null ? "no hand" : "hand";
                if (pose != lastPose) { Console.WriteLine($"  ({pose})"); lastPose = pose; }
                if (++frames % 150 == 0)
                {
                    Console.WriteLine($"  {frames / sw.Elapsed.TotalSeconds:0} frames/s, tracking {trackMs / frames:0.0} ms a frame; {sender.Status}");
                }
            }
            // Let go of anything held on the other machine before leaving.
            IReadOnlyList<GestureEvent> last = recognizer.Next(null, 640, 480);
            if (look is not null) last = look.Map(last, -1, -1, null, DateTime.UtcNow);
            sender.SendAsync(last, default).GetAwaiter().GetResult();
        }
        if (dictation is null) Loop();
        else
        {
            // The caption needs the app's main loop on this thread: the camera loop runs beside it.
            var t = new Thread(() => { try { Loop(); } finally { Sd.sd_stop(); } }) { IsBackground = true, Name = "gestures" };
            t.Start();
            Console.CancelKeyPress += (_, _) => Sd.sd_stop();
            Sd.sd_run();
            stop.Cancel();
            t.Join();
        }
        Sd.sd_camera_stop();
        return 0;
    }
}
