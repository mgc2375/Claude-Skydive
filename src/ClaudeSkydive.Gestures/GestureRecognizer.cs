using System.Text.Json.Serialization;

namespace ClaudeSkydive.Gestures;

public enum GestureKind { Move, Down, Up, Scroll, Pause, Stop, Point, Lost, Laser, InkDown, InkUp, LaserOff }

/// <summary>
/// One gesture, as sent between devices. X and Y are 0..1 across whatever screen the receiver maps them to
/// (so the camera machine needs no idea of the target's screens).
/// </summary>
public sealed record GestureEvent(GestureKind Kind, double X, double Y, MouseButton Button = MouseButton.Left, int Notches = 0, long Seq = 0)
{
    [JsonIgnore] public string Describe => Kind switch
    {
        GestureKind.Move => $"move {X:0.000},{Y:0.000}",
        GestureKind.Down or GestureKind.Up => $"{Kind.ToString().ToLowerInvariant()} {Button.ToString().ToLowerInvariant()} at {X:0.000},{Y:0.000}",
        GestureKind.Scroll => $"scroll {Notches}",
        GestureKind.Laser => $"laser {X:0.000},{Y:0.000}",
        _ => Kind.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// The One Euro filter (Casiez et al.): smooths jitter when the hand is still, follows fast when it
/// moves. The usual way to make a tracked point usable as a pointer.
/// </summary>
public sealed class OneEuro
{
    private readonly double _minCutoff, _beta, _dCutoff;
    private double? _x, _dx;
    private DateTime _t;
    public OneEuro(double minCutoff = 1.2, double beta = 8.0, double dCutoff = 1.0) { _minCutoff = minCutoff; _beta = beta; _dCutoff = dCutoff; }

    public double Filter(double value, DateTime at)
    {
        if (_x is null) { _x = value; _dx = 0; _t = at; return value; }
        var dt = Math.Clamp((at - _t).TotalSeconds, 1e-3, 0.5);
        _t = at;
        var dx = (value - _x.Value) / dt;
        _dx = _dx!.Value + Alpha(_dCutoff, dt) * (dx - _dx.Value);
        var cutoff = _minCutoff + _beta * Math.Abs(_dx.Value);
        _x += Alpha(cutoff, dt) * (value - _x.Value);
        return _x.Value;
    }

    public void Reset() { _x = null; _dx = null; }

    private static double Alpha(double cutoff, double dt) { var tau = 1 / (2 * Math.PI * cutoff); return 1 / (1 + tau / dt); }
}

/// <summary>
/// Hand points to mouse gestures:
/// - the knuckles (index and middle base) move the pointer: they stay put when you pinch, so clicks land where you aim;
/// - thumb + index pinch: left button down, release: up (hold and move to drag);
/// - thumb + middle pinch: right click;
/// - index + middle up, the rest folded: scroll by moving the hand up or down;
/// - open palm held: pause (or resume) every agent; fist held: emergency stop;
/// - only the index up, held still: "point" - show Claude what is under it.
/// Losing the hand lets go of any held button.
/// Laser mode (toggled by holding a "rock" sign - index and pinky up - or started with Laser): the index
/// fingertip drives a red laser dot with a trail on the other screen, a pinch draws ink; nothing clicks.
/// </summary>
public sealed class GestureRecognizer
{
    private readonly OneEuro _fx = new(), _fy = new(),
        // Sweep reads the hand through a heavier filter: webcam noise is the jumpiness, and a relative
        // pointer adds every bit of it up.
        _sx = new(minCutoff: 1.5, beta: 6), _sy = new(minCutoff: 1.5, beta: 6), _lx = new(minCutoff: 1.5, beta: 12), _ly = new(minCutoff: 1.5, beta: 12);
    private bool _inking;
    /// <summary>Laser pointer mode: the fingertip is a laser, a pinch draws; no mouse at all.</summary>
    public bool Laser { get; set; }
    private bool _leftDown, _rightPinch;
    private string _pose = "";
    private DateTime _poseSince;
    private bool _poseFired;
    private double? _scrollFromY;
    private double _scrollCarry;
    private (double X, double Y, DateTime At)? _still;
    private bool _pointFired;
    private long _seq;

    /// <summary>The webcam faces you: mirror so moving right moves the pointer right.</summary>
    public bool Mirror { get; init; } = true;
    /// <summary>The part of the camera image that covers the whole screen (you need not reach the edges).</summary>
    public (double X0, double Y0, double X1, double Y1) Active { get; init; } = (0.2, 0.15, 0.8, 0.75);
    // Gestures must be deliberate: moving an open hand around never triggers one.
    public double PinchOn { get; init; } = 0.30;
    public double PinchOff { get; init; } = 0.45;
    /// <summary>A pinch, or a new pose, must hold this many frames in a row before it counts (~0.1 s).</summary>
    public int Settle { get; init; } = 3;
    /// <summary>Palm (pause) and fist (stop) only count while the hand is still: knuckle speed below this, box widths per second.</summary>
    public double StillSpeed { get; init; } = 0.25;
    /// <summary>The right-click pinch stays strict: thumb near the middle finger happens by accident far more often.</summary>
    public double RightPinchOn { get; init; } = 0.25;
    public TimeSpan HoldFor { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan PointFor { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>The fist (emergency stop) needs a longer hold: a hand often enters the camera curled up.</summary>
    public TimeSpan StopHoldFor { get; init; } = TimeSpan.FromMilliseconds(1000);
    private TimeSpan Hold(string pose) => pose == "fist" ? StopHoldFor : HoldFor;
    /// <summary>Screen fraction of hand travel per scroll notch.</summary>
    public double ScrollStep { get; init; } = 0.035;
    /// <summary>A finger is up when its tip is this much farther from the wrist than its middle joint.</summary>
    public double FingerUp { get; init; } = 1.15;

    /// <summary>
    /// Sweep (default): the hand moves the pointer the way a trackpad does, with acceleration - slow
    /// movements are fine-grained, a quick flick sweeps across the screen - so you never have to reach an
    /// exact spot in the air. The pointer stays where it is when the hand leaves the camera. Off: the
    /// hand's position in the camera maps straight to a screen position, as before.
    /// </summary>
    public bool Sweep { get; init; } = true;
    /// <summary>Screen travel per unit of hand travel (across the active box) when moving slowly.</summary>
    public double SweepGainSlow { get; init; } = 0.8;
    /// <summary>Same, at full speed.</summary>
    public double SweepGainFast { get; init; } = 1.8;
    /// <summary>Hand speed (active-box widths per second) where acceleration starts, and where it is full.</summary>
    public double SweepSlowSpeed { get; init; } = 0.25;
    public double SweepFastSpeed { get; init; } = 2.0;
    /// <summary>
    /// The still margin (active-box units): a resting hand must move this far before the pointer moves at
    /// all, so tracking noise and tremor never nudge it. The travel inside the margin is not added on when
    /// the move starts, so nothing jumps; once moving, the pointer follows every frame at full speed.
    /// </summary>
    public double StillMargin { get; init; } = 0.02;
    /// <summary>Below this hand speed (box widths per second) for <see cref="StillFrames"/> frames, the hand is at rest again.</summary>
    public double RestSpeed { get; init; } = 0.12;
    public int StillFrames { get; init; } = 4;
    private (double X, double Y)? _rest;
    private int _slowFrames;
    private bool _handMoving;
    private double _px = 0.5, _py = 0.5;
    private (double X, double Y, DateTime At)? _sweepFrom;
    private double _lastPinch = double.MaxValue;
    private int _leftFrames, _rightFrames;
    private string _candidate = "";
    private int _candidateFrames;
    private (double X, double Y, DateTime At)? _speedFrom;
    private double _handSpeed;

    /// <summary>Debounce a raw pose: it becomes the pose only after Settle frames in a row.</summary>
    private string Settled(string raw)
    {
        if (raw == _candidate) _candidateFrames++; else { _candidate = raw; _candidateFrames = 1; }
        return _candidateFrames >= Settle || _pose == "" ? raw : _pose;
    }

    /// <summary>Pointer ballistics: hand delta (box units) -> screen delta, faster hand = bigger gain.</summary>
    public (double X, double Y) SweepStep(double dx, double dy, double dt)
    {
        var speed = Math.Sqrt(dx * dx + dy * dy) / Math.Max(dt, 1e-3);
        var gain = SweepGain(speed);
        return (dx * gain, dy * gain);
    }

    /// <summary>
    /// The live pointer's step: the gain comes from a smoothed speed, not this frame's. A single frame's
    /// speed flickers with tracking noise, so its gain did too (a jumpy pointer); and a gain that is still
    /// high while the hand brakes carries the pointer past where it stopped. The average falls quickly
    /// (braking wins at once) and rises over a few frames.
    /// </summary>
    private (double X, double Y) SweepMove(double dx, double dy, double dt)
    {
        var v = Math.Sqrt(dx * dx + dy * dy) / Math.Max(dt, 1e-3);
        _sweepSpeed += (v - _sweepSpeed) * (v < _sweepSpeed ? 0.7 : 0.35);
        var gain = SweepGain(Math.Min(v, _sweepSpeed));
        return (dx * gain, dy * gain);
    }
    private double _sweepSpeed;

    private double SweepGain(double speed)
    {
        var t = Math.Clamp((speed - SweepSlowSpeed) / Math.Max(SweepFastSpeed - SweepSlowSpeed, 1e-6), 0, 1);
        return SweepGainSlow + (SweepGainFast - SweepGainSlow) * t * t * (3 - 2 * t);
    }

    public IReadOnlyList<GestureEvent> Next(Hand? hand, int frameWidth, int frameHeight)
    {
        var events = new List<GestureEvent>();
        void Emit(GestureKind k, double x, double y, MouseButton b = MouseButton.Left, int n = 0) => events.Add(new GestureEvent(k, x, y, b, n, ++_seq));
        if (hand is null)
        {
            if (_inking) { Emit(GestureKind.InkUp, LastX, LastY); _inking = false; }
            if (_leftDown) { Emit(GestureKind.Up, LastX, LastY); _leftDown = false; }
            if (_pose != "" || LastX >= 0) Emit(GestureKind.Lost, LastX, LastY);
            _pose = "";
            _scrollFromY = null;
            _still = null;
            _fx.Reset(); _fy.Reset(); _sx.Reset(); _sy.Reset(); _rest = null; _slowFrames = 0; _handMoving = false;
            _lastPinch = double.MaxValue;
            _leftFrames = _rightFrames = 0; _candidate = ""; _candidateFrames = 0; _speedFrom = null; _handSpeed = 0;
            _sweepFrom = null; _sweepSpeed = 0; // the pointer stays put; the next hand picks up from here
            LastX = LastY = -1;
            return events;
        }

        var p = hand.Points;
        double W = frameWidth, H = frameHeight;
        double X(int i) => (Mirror ? W - p[i].X : p[i].X) / W;
        double Y(int i) => p[i].Y / H;
        double D(int a, int b) => Math.Sqrt(Math.Pow((p[a].X - p[b].X) / W, 2) + Math.Pow((p[a].Y - p[b].Y) / H, 2));
        var scale = Math.Max(1e-4, D(Hand.Wrist, Hand.MiddleMcp)); // hand size, so distance from the camera does not matter

        // Where: the knuckles, mapped from the active box to the screen, smoothed.
        double rawX = (X(Hand.IndexMcp) + X(Hand.MiddleMcp)) / 2, rawY = (Y(Hand.IndexMcp) + Y(Hand.MiddleMcp)) / 2;
        var (ax0, ay0, ax1, ay1) = Active;
        {
            var bxs = rawX / (ax1 - ax0); var bys = rawY / (ay1 - ay0);
            if (_speedFrom is { } f0 && hand.At > f0.At)
            {
                var v = Math.Sqrt(Math.Pow(bxs - f0.X, 2) + Math.Pow(bys - f0.Y, 2)) / (hand.At - f0.At).TotalSeconds;
                _handSpeed += (v - _handSpeed) * 0.4; // a little smoothing
            }
            _speedFrom = (bxs, bys, hand.At);
        }
        double sx, sy;
        if (Sweep)
        {
            // Relative: smoothed hand position in box units (not clamped, so the camera's edge is no wall).
            var bx = _sx.Filter((rawX - ax0) / (ax1 - ax0), hand.At);
            var by = _sy.Filter((rawY - ay0) / (ay1 - ay0), hand.At);
            if (_rest is not { } rest) _rest = (bx, by);
            else if (!_handMoving && Math.Sqrt(Math.Pow(bx - rest.X, 2) + Math.Pow(by - rest.Y, 2)) > StillMargin) _handMoving = true;
            if (_sweepFrom is { } from && _handMoving)
            {
                var dt = (hand.At - from.At).TotalSeconds;
                var (mx, my) = SweepMove(bx - from.X, by - from.Y, dt);
                // Back at rest: the margin is centred where the hand stopped.
                var speed = Math.Sqrt(Math.Pow(bx - from.X, 2) + Math.Pow(by - from.Y, 2)) / Math.Max(dt, 1e-3);
                _slowFrames = speed < RestSpeed ? _slowFrames + 1 : 0;
                if (_slowFrames >= StillFrames) { _handMoving = false; _rest = (bx, by); _slowFrames = 0; _sweepSpeed = 0; }
                // Closing a pinch nudges the knuckles; the pointer holds still until the button is down
                // (Skydive presses only where the pointer has arrived). Held, it moves again: a drag.
                var closing = !_leftDown && !_rightPinch && _lastPinch < PinchOff;
                if (!closing)
                {
                    _px = Math.Clamp(_px + mx, 0, 1);
                    _py = Math.Clamp(_py + my, 0, 1);
                }
            }
            _sweepFrom = (bx, by, hand.At);
            sx = _px; sy = _py;
        }
        else
        {
            sx = Math.Clamp(_fx.Filter(Math.Clamp((rawX - ax0) / (ax1 - ax0), 0, 1), hand.At), 0, 1);
            sy = Math.Clamp(_fy.Filter(Math.Clamp((rawY - ay0) / (ay1 - ay0), 0, 1), hand.At), 0, 1);
        }

        // What: fingers up or folded (tip farther from the wrist than its middle joint), and pinches.
        bool Up(int tip, int pip) => D(Hand.Wrist, tip) > D(Hand.Wrist, pip) * FingerUp;
        bool index = Up(Hand.IndexTip, Hand.IndexPip), middle = Up(Hand.MiddleTip, Hand.MiddlePip);
        bool ring = Up(Hand.RingTip, Hand.RingPip), pinky = Up(Hand.PinkyTip, Hand.PinkyPip);
        bool thumb = D(Hand.ThumbTip, Hand.PinkyMcp) > D(Hand.ThumbIp, Hand.PinkyMcp) * 1.1;
        // A pinch has the fingertip held out from the palm; in a fist the thumb also touches a curled
        // index finger, so without this a fist would click.
        bool Reaching(int tip, int mcp) => D(Hand.Wrist, tip) > D(Hand.Wrist, mcp) * 1.25;
        var pinchIndex = Reaching(Hand.IndexTip, Hand.IndexMcp) ? D(Hand.ThumbTip, Hand.IndexTip) / scale : double.MaxValue;
        var pinchMiddle = Reaching(Hand.MiddleTip, Hand.MiddleMcp) ? D(Hand.ThumbTip, Hand.MiddleTip) / scale : double.MaxValue;
        _lastPinch = Math.Min(pinchIndex, pinchMiddle);

        // Left button: thumb + index, with hysteresis so a shaky pinch does not click twice. (Not in laser mode: it never clicks.)
        if (Laser) { }
        else if (!_leftDown && (_leftFrames = pinchIndex < PinchOn && pinchMiddle > PinchOn ? _leftFrames + 1 : 0) >= Settle) { _leftDown = true; _leftFrames = 0; Emit(GestureKind.Down, sx, sy); }
        else if (_leftDown && pinchIndex > PinchOff && D(Hand.ThumbTip, Hand.IndexTip) / scale > PinchOff) { _leftDown = false; Emit(GestureKind.Up, sx, sy); }
        // Right click: thumb + middle, on release.
        if (Laser) { }
        else if (!_leftDown && !_rightPinch && (_rightFrames = pinchMiddle < RightPinchOn && pinchIndex > PinchOn ? _rightFrames + 1 : 0) >= Settle) { _rightPinch = true; _rightFrames = 0; }
        else if (_rightPinch && pinchMiddle > PinchOff)
        {
            _rightPinch = false;
            Emit(GestureKind.Down, sx, sy, MouseButton.Right);
            Emit(GestureKind.Up, sx, sy, MouseButton.Right);
        }

        // The rock sign (index + pinky up, middle + ring folded) held: laser mode on / off.
        var rock = index && pinky && !middle && !ring;
        if (rock)
        {
            if (_pose != "rock") { _pose = "rock"; _poseSince = hand.At; _poseFired = false; }
            else if (!_poseFired && hand.At - _poseSince >= HoldFor)
            {
                _poseFired = true;
                if (_leftDown) { _leftDown = false; Emit(GestureKind.Up, sx, sy); }
                if (_inking) { _inking = false; Emit(GestureKind.InkUp, LastX, LastY); }
                Laser = !Laser;
                if (!Laser) Emit(GestureKind.LaserOff, sx, sy);
            }
            return events;
        }

        if (Laser)
        {
            // The fingertip itself (a laser goes where you point), smoothed a little less than the pointer.
            double tx = Math.Clamp((X(Hand.IndexTip) - ax0) / (ax1 - ax0), 0, 1), ty = Math.Clamp((Y(Hand.IndexTip) - ay0) / (ay1 - ay0), 0, 1);
            tx = Math.Clamp(_lx.Filter(tx, hand.At), 0, 1);
            ty = Math.Clamp(_ly.Filter(ty, hand.At), 0, 1);
            var pinch = D(Hand.ThumbTip, Hand.IndexTip) / scale;
            if (!_inking && pinch < PinchOn) { _inking = true; Emit(GestureKind.InkDown, tx, ty); }
            else if (_inking && pinch > PinchOff) { _inking = false; Emit(GestureKind.InkUp, tx, ty); }
            if (LastX < 0 || Math.Abs(tx - LastX) > 0.0005 || Math.Abs(ty - LastY) > 0.0005)
            {
                Emit(GestureKind.Laser, tx, ty);
                LastX = tx; LastY = ty;
            }
            // Pause / stop still work in laser mode: safety first.
            var lpose = index && middle && ring && pinky && thumb ? "palm" : !index && !middle && !ring && !pinky ? "fist" : "laser";
            if (lpose != _pose) { _pose = lpose; _poseSince = hand.At; _poseFired = false; }
            if (lpose is "palm" or "fist" && _handSpeed > StillSpeed) _poseSince = hand.At;
            if (!_poseFired && (lpose is "palm" or "fist") && hand.At - _poseSince >= Hold(lpose))
            {
                _poseFired = true;
                Emit(lpose == "palm" ? GestureKind.Pause : GestureKind.Stop, tx, ty);
            }
            return events;
        }

        var pose = _leftDown || _rightPinch ? "pinch"
            : Settled(index && middle && ring && pinky && thumb ? "palm"
                : !index && !middle && !ring && !pinky ? "fist"
                : index && middle && !ring && !pinky ? "two"
                : index && !middle && !ring && !pinky ? "point"
                : "other");
        if (pose != _pose) { _pose = pose; _poseSince = hand.At; _poseFired = false; _scrollFromY = null; _still = null; _pointFired = false; }

        if (pose == "two")
        {
            // Scrolling: the pointer stays where it was; hand height drives the wheel.
            _scrollFromY ??= rawY;
            var travel = (_scrollFromY.Value - rawY) / ScrollStep + _scrollCarry;
            var notches = (int)Math.Truncate(travel);
            if (notches != 0)
            {
                Emit(GestureKind.Scroll, LastX < 0 ? sx : LastX, LastY < 0 ? sy : LastY, n: notches);
                _scrollCarry = travel - notches;
                _scrollFromY = rawY;
            }
            return events;
        }
        _scrollCarry = 0;

        // Palm and fist only count held still: an open hand sweeping the pointer is not a pause.
        if (pose is "palm" or "fist" && _handSpeed > StillSpeed) _poseSince = hand.At;
        if (!_poseFired && (pose is "palm" or "fist") && hand.At - _poseSince >= Hold(pose))
        {
            _poseFired = true;
            Emit(pose == "palm" ? GestureKind.Pause : GestureKind.Stop, sx, sy);
        }

        if (pose == "point")
        {
            // Held still for a moment: point it out to Claude.
            if (_still is null || Math.Abs(sx - _still.Value.X) > 0.015 || Math.Abs(sy - _still.Value.Y) > 0.015) { _still = (sx, sy, hand.At); _pointFired = false; }
            else if (!_pointFired && hand.At - _still.Value.At >= PointFor) { _pointFired = true; Emit(GestureKind.Point, sx, sy); }
        }

        // Moves are only sent when the pointer really moved (less traffic, no jitter on screen).
        if (LastX < 0 || Math.Abs(sx - LastX) > 0.0008 || Math.Abs(sy - LastY) > 0.0008)
        {
            Emit(GestureKind.Move, sx, sy);
            LastX = sx; LastY = sy;
        }
        return events;
    }

    public double LastX { get; private set; } = -1;
    public double LastY { get; private set; } = -1;
}
