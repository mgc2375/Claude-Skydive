using ClaudeSkydive.Gestures;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// skydived --head-track [port]
/// Local only: the webcam watches your face and streams the head pose to the glasses app on this Mac
/// (loopback UDP, see <see cref="HeadLink"/>). No hand models, no link to another machine. Runs until Ctrl+C.
/// With --gestures-send ... --gaze the same stream runs alongside the hands, from the same camera.
/// </summary>
internal static class HeadTrackServer
{
    private static Sd.FaceCallback? _face; // kept alive while the camera holds it

    /// Starts the face stream on the camera's frames; call before or after sd_camera_start.
    public static HeadLink Attach(int port)
    {
        var link = new HeadLink(port);
        var frames = 0L;
        var seen = 0L;
        _face = (cx, cy, w, h, yaw, pitch, roll, conf) =>
        {
            link.Send(cx, cy, w, h, yaw, pitch, roll, conf);
            frames++;
            if (cx >= 0) seen++;
            if (frames % 300 == 0) Console.WriteLine($"  head: face seen in {100.0 * seen / frames:0}% of {frames} frames");
        };
        Sd.sd_face_track(_face);
        return link;
    }

    public static int Run(int port)
    {
        using var link = Attach(port);
        if (Sd.sd_camera_start(640, 480, null!) != 0) { Console.Error.WriteLine($"Camera: {Sd.LastError}"); return 2; }
        Console.WriteLine($"Head tracking: webcam -> glasses app on 127.0.0.1:{link.Port}. Ctrl+C to stop.");
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        stop.Wait();
        Sd.sd_face_track(null);
        Sd.sd_camera_stop();
        return 0;
    }
}
