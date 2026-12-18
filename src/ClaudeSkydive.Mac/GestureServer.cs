using System.Text.Json.Nodes;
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

    public static int Run(string target, string code, string device, bool mirror, string? relayToken, bool laser = false, int gazePort = 0, bool headAim = false, bool app = false, bool voice = false)
    {
        var (host, port) = GestureRelay.IsRelay(target) ? (target, 0)
            : target.LastIndexOf(':') is var i and > 0 && int.TryParse(target[(i + 1)..], out var p) ? (target[..i], p) : (target, GestureLink.DefaultPort);
        Console.WriteLine($"Webcam gestures -> {(port == 0 ? $"the relay {host}" : $"{host}:{port}")} as '{device}'.");
        string models;
        try { models = HandModels.EnsureAsync(m => Console.WriteLine(m), default).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine($"The hand models could not be fetched: {ex.Message}"); return 2; }
        using var tracker = new HandTracker(Path.Combine(models, HandModels.Palm), Path.Combine(models, HandModels.Hand));
        var recognizer = new GestureRecognizer { Mirror = mirror, Laser = laser, RockTurnsOff = !app };
        var holoGestures = new HoloGestures { Mirror = mirror };
        void Use(HandProfile p)
        {
            recognizer.Apply(p);
            (holoGestures.PinchOn, holoGestures.PinchOff) = (recognizer.PinchOn, recognizer.PinchOff);
        }
        var profile = HandProfile.Load();
        Use(profile);
        recognizer.Model = GestureModel.Load();
        if (recognizer.Model is not null) Console.WriteLine("Using your own trained gestures.");
        using var stop = new CancellationTokenSource();
        // Run by the glasses app (--app): commands come as JSON lines on stdin, news goes out as "@{...}" lines.
        var commands = new System.Collections.Concurrent.ConcurrentQueue<JsonObject>();
        void Tell(JsonObject m) { if (app) Console.WriteLine("@" + m.ToJsonString()); }
        if (app) AppLink.Read(commands.Enqueue, stop.Cancel);
        using var sender = new GestureSender(host, port, code, device, relayToken);
        sender.Said += m => Console.WriteLine($"link: {m}");
        // Look and pinch: the glasses app on this Mac reports where the head points on the PC's picture.
        using var gaze = gazePort > 0 ? new GazeLink(gazePort) : null;
        var look = gaze is null ? null : new LookAndPinch();
        // By default the hand alone drives the pointer and the head only moves the display; --head-aim lets the head aim too.
        if (gaze is not null) Console.WriteLine(headAim
            ? $"Look and pinch: gaze on 127.0.0.1:{gaze.Port}; your head aims, your hand fine-tunes and clicks."
            : $"Glasses: linked on 127.0.0.1:{gaze.Port}; your hand drives the pointer, your head only moves the display.");

        // Holo mode (with the glasses app): the Revit model comes over the same link and is handled on the Mac.
        using var holo = gaze is null ? null : new HoloLocal();
        var holoOn = false;     // as the camera loop runs it
        var holoWanted = 0;     // as the glasses app asked (set from the link's thread)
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
        // With the glasses app on this Mac, the same camera also tracks the head (anchors stay put in the room).
        using var head = gaze is null ? null : HeadTrackServer.Attach(HeadLink.DefaultPort);
        if (Sd.sd_camera_start(640, 480, _frames) != 0) { Console.Error.WriteLine($"Camera: {Sd.LastError}"); Tell(new() { ["t"] = "error", ["say"] = $"Camera: {Sd.LastError}" }); return 2; }
        Console.WriteLine($"Camera on; tracking on {tracker.Device}. Show your hand. Ctrl+C to stop.");
        Console.WriteLine("  Gestures (deliberate only: moving an open hand just moves the pointer):");
        Console.WriteLine("    move your hand ........ sweeps the pointer: slow = fine, quick flick = across the screen");
        Console.WriteLine("    hand leaves camera .... pointer stays where it is; bring it back anywhere");
        Console.WriteLine("    pinch thumb + index ... left click; hold the pinch and move to drag");
        Console.WriteLine("    pinch thumb + middle .. right click");
        Console.WriteLine("    two fingers up ........ scroll: move the hand up or down");
        Console.WriteLine("    index pointing, still . show Claude this spot (0.8 s)");
        Console.WriteLine("    open palm, held still 0.6 s .. pause / resume the agents");
        Console.WriteLine("    fist, held still 1 s ......... emergency stop");
        Console.WriteLine($"    rock sign, held ....... laser pointer {(laser ? "off" : "on")} (point with a fingertip; pinch = touch: tap, push the page, hold then drag; middle pinch draws)");
        if (gaze is not null) Console.WriteLine("    both hands two fingers up, held .. glasses: window <-> holo");

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        // Voice: hold the talk key on this Mac, and what you say is typed on the PC.
        async Task Send(JsonObject m)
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
            HandCalibration? calibration = null;
            var thenTrain = false;             // the measuring is the first part of a training run
            GestureTraining? training = null;
            GestureRecognizer? practice = null; // trying gestures out: recognized, shown, sent nowhere
            void Scores(GestureModel? m)
            {
                var list = new JsonArray();
                foreach (var label in GestureModel.Labels)
                    if (m?.Scores.FirstOrDefault(s => s.Label == label) is { } s)
                        list.Add((JsonNode)new JsonObject { ["key"] = label, ["right"] = Math.Round(s.Right, 3), ["like"] = s.MixedUpWith, ["used"] = m.Trusts(label) });
                Tell(new() { ["t"] = "model", ["scores"] = list });
            }
            Scores(recognizer.Model);
            // The hand as tracked (fractions of the camera picture, not mirrored), for the glasses app to draw.
            var latestSize = (W: 640, H: 480);
            void Draw(Hand? h, string? seen)
            {
                var pts = new JsonArray();
                if (h is not null) foreach (var p in h.Points) { pts.Add((JsonNode)Math.Round(p.X / latestSize.W, 3)); pts.Add((JsonNode)Math.Round(p.Y / latestSize.H, 3)); }
                Tell(new() { ["t"] = "hand", ["pts"] = pts, ["see"] = seen });
            }
            var windowFrames = 0;
            // Numbers only (where the fingertip was, where the pointer went), for this run only: to see afterwards why it felt wrong.
            StreamWriter? trace = null;
            var traced = 0;
            var began = DateTime.UtcNow;
            if (app)
                try
                {
                    trace = new StreamWriter(Path.Combine(DaemonInfo.Directory, "pointer-trace.csv")) { AutoFlush = true };
                    trace.WriteLine("ms,laser,tip_x,tip_y,out_x,out_y,pinch_index,pinch_middle,fingers,score,seen,events");
                }
                catch (IOException) { }
            using var closeTrace = trace;
            var window = Stopwatch.StartNew();
            // Let go of everything held on the other machine.
            void LetGo()
            {
                IReadOnlyList<GestureEvent> release = recognizer.Next(null, 640, 480);
                if (look is not null) release = look.Map(release, -1, -1, null, DateTime.UtcNow);
                sender.SendAsync(release, stop.Token).GetAwaiter().GetResult();
            }
            while (!stop.IsCancellationRequested)
            {
                try { ready.Wait(stop.Token); } catch (OperationCanceledException) { break; }
                var f = Interlocked.Exchange(ref latest, null);
                if (f is null) continue;
                latestSize = (f.Width, f.Height);
                var t0 = Stopwatch.GetTimestamp();
                if (holo is not null && (Volatile.Read(ref holoWanted) == 1) != holoOn)
                {
                    holoOn = !holoOn;
                    if (holoOn) LetGo(); // into holo: nothing stays held on the PC
                }
                while (commands.TryDequeue(out var c))
                {
                    switch ((string?)c["t"])
                    {
                        case "tune":
                            profile.Speed = (double?)c["speed"] ?? profile.Speed;
                            profile.Acceleration = (double?)c["acceleration"] ?? profile.Acceleration;
                            profile.Steadiness = (double?)c["steadiness"] ?? profile.Steadiness;
                            profile.ScrollSpeed = (double?)c["scroll"] ?? profile.ScrollSpeed;
                            Use(profile);
                            profile.Save();
                            break;
                        case "calibrate":
                            LetGo();
                            practice = null;
                            training = null;
                            thenTrain = false;
                            calibration = new HandCalibration(profile, recognizer.Active, mirror);
                            break;
                        case "train":
                            LetGo();
                            practice = null;
                            training = null;
                            calibration = new HandCalibration(profile, recognizer.Active, mirror);
                            thenTrain = true;
                            break;
                        case "laser":
                            var on = (bool?)c["on"] ?? true;
                            if (on == recognizer.Laser) break;
                            LetGo();
                            recognizer.Laser = on;
                            if (!on) sender.SendAsync(new[] { new GestureEvent(GestureKind.LaserOff, 0, 0) }, stop.Token).GetAwaiter().GetResult();
                            break;
                        case "practice":
                            LetGo();
                            practice = null;
                            if ((bool?)c["on"] == true && calibration is null && training is null)
                            {
                                practice = new GestureRecognizer { Mirror = mirror, Model = recognizer.Model, Laser = recognizer.Laser, RockTurnsOff = !app };
                                practice.Apply(profile);
                            }
                            break;
                        case "calibrate-cancel":
                            calibration = null;
                            training = null;
                            practice = null;
                            thenTrain = false;
                            Tell(new() { ["t"] = "calib", ["cancelled"] = true });
                            break;
                        case "uncalibrate":
                            profile = new HandProfile { Speed = profile.Speed, Acceleration = profile.Acceleration, Steadiness = profile.Steadiness, ScrollSpeed = profile.ScrollSpeed };
                            Use(profile);
                            profile.Save();
                            recognizer.Model = null;
                            GestureModel.Forget();
                            Scores(null);
                            break;
                    }
                }
                // Two hands when holo mode is possible (two-handed gestures); the first one also drives the pointer.
                var hands = holo is null ? (tracker.Track(f) is { } one ? new[] { one } : Array.Empty<Hand>()) : tracker.TrackAll(f, 2);
                var hand = hands.Count > 0 ? hands[0] : null;
                trackMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                windowFrames++;
                if (window.Elapsed.TotalSeconds >= 1)
                {
                    Tell(new() { ["t"] = "state", ["fps"] = Math.Round(windowFrames / window.Elapsed.TotalSeconds), ["hand"] = hand is not null, ["link"] = sender.Status, ["laser"] = recognizer.Laser });
                    windowFrames = 0;
                    window.Restart();
                }
                if (calibration is not null)
                {
                    // Nothing goes to the PC while the hand is being measured.
                    var s = calibration.Next(hand, f.Width, f.Height, f.At);
                    if (thenTrain) Draw(hand, null);
                    if (!s.Done || !thenTrain) Tell(new() { ["t"] = "calib", ["step"] = s.Step, ["of"] = s.Of, ["title"] = s.Title, ["say"] = s.Say, ["progress"] = s.Progress, ["hand"] = s.Hand, ["done"] = s.Done });
                    if (s.Done)
                    {
                        // Sliders moved meanwhile win over the ones calibration started with.
                        var r = calibration.Result;
                        (r.Speed, r.Acceleration, r.Steadiness, r.ScrollSpeed) = (profile.Speed, profile.Acceleration, profile.Steadiness, profile.ScrollSpeed);
                        profile = r;
                        Use(profile);
                        profile.Save();
                        calibration = null;
                        if (thenTrain) training = new GestureTraining();
                        thenTrain = false;
                    }
                    continue;
                }
                if (training is not null)
                {
                    var s = training.Next(hand, f.At);
                    Draw(hand, null);
                    var reps = new JsonObject();
                    foreach (var (label, n) in s.Reps) reps[label] = n;
                    if (s.Finished)
                    {
                        recognizer.Model = training.Result;
                        recognizer.Model!.Save();
                        training = null;
                        Scores(recognizer.Model);
                        Console.WriteLine("Trained: " + string.Join(", ", recognizer.Model.Scores.Select(x => $"{x.Label} {x.Right:P0}" + (x.MixedUpWith is { } like ? $" (like {like})" : ""))));
                    }
                    Tell(new() { ["t"] = "train", ["key"] = s.Gesture, ["recording"] = s.Recording, ["progress"] = s.Progress, ["n"] = s.Done, ["of"] = s.Of,
                        ["reps"] = reps, ["again"] = s.Again, ["done"] = s.Finished, ["hand"] = hand is not null });
                    continue;
                }
                if (practice is not null)
                {
                    var did = practice.Next(hand, f.Width, f.Height);
                    Draw(hand, hand is null ? null : practice.Seen);
                    foreach (var e in did.Where(e => e.Kind is not (GestureKind.Move or GestureKind.Laser or GestureKind.Lost or GestureKind.PanEnd)))
                        Tell(new() { ["t"] = "did", ["what"] = e.Kind.ToString().ToLowerInvariant(), ["button"] = e.Button.ToString().ToLowerInvariant(), ["n"] = e.Notches, ["dy"] = e.DY });
                    continue;
                }
                IReadOnlyList<GestureEvent> events = recognizer.Next(hand, f.Width, f.Height);
                if (trace is not null && hand is not null && traced++ < 40_000)
                {
                    var h = HandFeatures.From(hand, f.Width, f.Height, mirror);
                    trace.WriteLine(FormattableString.Invariant($"{(f.At - began).TotalMilliseconds:0},{(recognizer.Laser ? 1 : 0)},{1 - hand.Points[Hand.IndexTip].X / f.Width:0.0000},{hand.Points[Hand.IndexTip].Y / f.Height:0.0000},{recognizer.LastX:0.0000},{recognizer.LastY:0.0000},{h.PinchIndex:0.00},{h.PinchMiddle:0.00},{string.Join(' ', h.Fingers.Select(v => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))},{hand.Score:0.00},{recognizer.Seen},{string.Join(' ', events.Where(e => e.Kind is not (GestureKind.Move or GestureKind.Laser or GestureKind.Pan)).Select(e => e.Kind == GestureKind.Touch ? $"Touch{e.Notches}" : e.Kind.ToString()))}"));
                }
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
                    events = look.Map(events, recognizer.LastX, recognizer.LastY, headAim ? gaze.Latest : null, DateTime.UtcNow);
                    if (look.HasPointer && hand is not null) gaze.SendAim(look.Pointer.X, look.Pointer.Y, look.State);
                }
                if (events.Count > 0) sender.SendAsync(events, stop.Token).GetAwaiter().GetResult();
                foreach (var e in events.Where(e => e.Kind is not (GestureKind.Move or GestureKind.Laser or GestureKind.Pan or GestureKind.Touch))) Console.WriteLine($"  {e.Describe}");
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
            Sd.sd_face_track(null);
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
