using System.Diagnostics;
using System.Runtime.InteropServices;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// skydived --gestures-send host[:port] | wss://relay --code XXXXX-XXXXX [--relay-token T] [--name this-mac] [--no-mirror]
/// The webcam end: camera -> hand tracking -> gestures -> the encrypted link to the machine being
/// controlled (its skydived runs with --gestures and shows the pairing code). Runs until Ctrl+C.
/// </summary>
internal static class GestureServer
{
    private static Sd.FrameCallback? _frames; // kept alive while the camera holds it

    public static int Run(string target, string code, string device, bool mirror, string? relayToken, bool laser = false)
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
            var hand = tracker.Track(f);
            trackMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            var events = recognizer.Next(hand, f.Width, f.Height);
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
        sender.SendAsync(recognizer.Next(null, 640, 480), default).GetAwaiter().GetResult();
        Sd.sd_camera_stop();
        return 0;
    }
}
