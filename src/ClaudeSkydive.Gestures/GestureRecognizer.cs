using System.Text.Json.Serialization;

namespace ClaudeSkydive.Gestures;

public enum GestureKind { Move, Down, Up, Scroll, Pause, Stop, Point, Lost, Laser, InkDown, InkUp, LaserOff, Pan, PanEnd, Touch }

/// <summary>
/// One gesture, as sent between devices. X and Y are 0..1 across whatever screen the receiver maps them to
/// (so the camera machine needs no idea of the target's screens).
/// Pan: the page at X, Y is pushed by DX, DY screens. PanEnd: let go, at DX, DY screens a second.
/// Touch: Notches says how the finger is on the glass (0 off, 1 on, 2 held: ready to drag).
/// </summary>
public sealed record GestureEvent(GestureKind Kind, double X, double Y, MouseButton Button = MouseButton.Left, int Notches = 0, long Seq = 0, double DX = 0, double DY = 0)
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
    private double _minCutoff;
    private readonly double _beta, _dCutoff;
    private double? _x, _dx;
    private DateTime _t;
    public OneEuro(double minCutoff = 1.2, double beta = 8.0, double dCutoff = 1.0) { _minCutoff = minCutoff; _beta = beta; _dCutoff = dCutoff; }

    /// <summary>Lower = steadier at rest. Safe to change while running.</summary>
    public double MinCutoff { get => _minCutoff; set => _minCutoff = value; }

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
/// Laser mode (toggled by holding a "rock" sign - index and pinky up - or started with Laser): the mouse goes
/// where the index fingertip points, with a red laser dot and trail on it, and a pinch is a finger on glass
/// (<see cref="TouchPinch"/>). Thumb + middle draws ink instead of right-clicking.
/// </summary>
public sealed class GestureRecognizer
{
    private readonly OneEuro _fx = new(), _fy = new(),
        _sx = SweepFilter(0.5), _sy = SweepFilter(0.5);
    private bool _inking;
    private DateTime _laserAt;

    // ---- the fingertip as the pointer (laser mode)
    private readonly OneEuro _lx = new(minCutoff: 1.5, beta: 12), _ly = new(minCutoff: 1.5, beta: 12);
    private readonly List<(DateTime At, double X, double Y, double Pinch)> _pointed = new();
    private (double X, double Y)? _held;
    private double _offX, _offY;
    private DateTime _pointAt;
    private bool _dragging;
    private readonly TouchPinch _touch = new();
    private readonly OneEuro _mx = new(minCutoff: 1.5, beta: 12), _my = new(minCutoff: 1.5, beta: 12);
    private int _apartFrames;
    private double _dotX = -1, _dotY = -1;
    private const double DragStart = 0.012;

    /// <summary>
    /// Where the fingertip points, 0..1. Nothing ever stops or steers it except a press that has really happened:
    /// guessing that one might be coming made the pointer stutter. While pressed it stays on the spot, then moves
    /// by as much as the finger does (a drag); let go, it slides back under the fingertip.
    /// </summary>
    private (double X, double Y) Point(double rawX, double rawY, double pinch, bool opening, DateTime at)
    {
        double tx = _lx.Filter(rawX, at), ty = _ly.Filter(rawY, at);
        var dt = Math.Clamp((at - _pointAt).TotalSeconds, 0, 0.1);
        _pointAt = at;
        double x, y;
        if (_scrolling && !_leftDown && !_rightPinch) (x, y) = _held ??= (_px, _py);
        else if (!_leftDown && !_rightPinch)
        {
            if (_held is { } was) { (_offX, _offY) = (was.X - tx, was.Y - ty); _held = null; }
            _dragging = false;
            var left = Math.Exp(-dt / 0.1);
            _offX *= left; _offY *= left;
            (x, y) = (tx + _offX, ty + _offY);
        }
        else
        {
            (x, y) = _held ??= (_px, _py);
            double dx = tx + _offX - x, dy = ty + _offY - y, far = Math.Sqrt(dx * dx + dy * dy);
            if (opening) // the finger straightens before it lets go: drop things where they were
            {
                if (_dragging) { (x, y) = Before(at); _held = (x, y); _dragging = false; }
                (_offX, _offY) = (x - tx, y - ty);
            }
            else if (_dragging || far > DragStart)
            {
                // A small move of a pinched finger is still a click; past that it drags, less that margin.
                if (!_dragging) { _dragging = true; _offX -= dx * DragStart / far; _offY -= dy * DragStart / far; }
                (x, y) = (tx + _offX, ty + _offY);
                _held = (x, y);
            }
        }
        (x, y) = (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
        _pointed.RemoveAll(p => at - p.At > TimeSpan.FromMilliseconds(400));
        _pointed.Add((at, x, y, pinch));
        return (x, y);
    }

    /// <summary>Where it pointed a tenth of a second ago.</summary>
    private (double, double) Before(DateTime at)
    {
        var p = _pointed.LastOrDefault(p => at - p.At >= TimeSpan.FromMilliseconds(100));
        return p == default ? (_px, _py) : (p.X, p.Y);
    }

    /// <summary>
    /// A pinch bends the very finger that points. Once one is certain, the press goes where the finger pointed
    /// before it began to close.
    /// </summary>
    private (double X, double Y) PressPoint()
    {
        var i = _pointed.Count - 1;
        if (i < 0) return (_px, _py);
        var open = _pointed.Max(p => double.IsFinite(p.Pinch) ? p.Pinch : 0);
        var shut = _pointed.Min(p => p.Pinch);
        while (i > 0 && _pointed[i].Pinch < open - 0.15 * (open - shut)) i--;
        var at = _pointed[i];
        var now = _pointed[^1];
        _held = (at.X, at.Y);
        _offX += at.X - now.X; _offY += at.Y - now.Y; // from here it moves by what the finger moves
        (_px, _py) = (at.X, at.Y);
        return _held.Value;
    }

    private void ForgetPoint()
    {
        _lx.Reset(); _ly.Reset();
        _pointed.Clear();
        _held = null; _dragging = false;
        _offX = _offY = 0;
    }
    /// <summary>Laser pointer mode: the fingertip is the mouse, with a red dot on it, and the middle-finger pinch draws.</summary>
    public bool Laser { get; set; }
    /// <summary>Whether the rock sign also switches the laser off. Where it starts on, a habitual rock sign must not.</summary>
    public bool RockTurnsOff { get; init; } = true;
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
    public double PinchOn { get; set; } = 0.30;
    public double PinchOff { get; set; } = 0.45;
    /// <summary>A pinch, or a new pose, must hold this many frames in a row before it counts (~0.1 s).</summary>
    public int Settle { get; init; } = 3;
    /// <summary>Palm (pause) and fist (stop) only count while the hand is still: knuckle speed below this, box widths per second.</summary>
    public double StillSpeed { get; init; } = 0.25;
    /// <summary>The right-click pinch stays strict: thumb near the middle finger happens by accident far more often.</summary>
    public double RightPinchOn { get; set; } = 0.25;
    public TimeSpan HoldFor { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan PointFor { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>The fist (emergency stop) needs a longer hold: a hand often enters the camera curled up.</summary>
    public TimeSpan StopHoldFor { get; init; } = TimeSpan.FromMilliseconds(1000);
    /// <summary>The rock sign changes how the pointer works, so it takes a longer hold too.</summary>
    public TimeSpan SwitchHoldFor { get; init; } = TimeSpan.FromMilliseconds(900);
    private TimeSpan Hold(string pose) => pose == "fist" ? StopHoldFor : HoldFor;
    /// <summary>Hand travel (fraction of the camera's height) per scroll notch, for a slow stroke.</summary>
    public double ScrollStep { get; init; } = 0.02;
    /// <summary>The person's scroll speed: 1 = normal.</summary>
    public double ScrollSpeed { get; set; } = 1;
    /// <summary>Hand wobble this small does not scroll, nor turn a scroll round (fraction of the camera's height).</summary>
    public double ScrollMargin { get; init; } = 0.01;
    /// <summary>The two-finger pose must hold this many frames in a row, hand not sweeping, before it scrolls (~0.2 s).</summary>
    public int ScrollSettle { get; init; } = 6;
    /// <summary>How much straighter the two raised fingers must be than the two folded ones: a relaxed hand is not a scroll.</summary>
    public double ScrollContrast { get; init; } = 0.2;
    private const double ScrollArmSpeed = 0.8; // box widths per second
    private readonly OneEuro _scrollY = new(minCutoff: 1.5, beta: 6);
    private DateTime _scrollAt;
    private bool _scrolling;
    private int _scrollFrames, _scrollLapse;

    /// <summary>The person's own trained gestures; without one, the finger rules decide. Change it between frames.</summary>
    public GestureModel? Model { get; set; }
    /// <summary>What the model makes of the hand now (null: none of the gestures).</summary>
    public string? Seen { get; private set; }

    /// <summary>
    /// Is the hand making this gesture? The finger rule must say so and the model, where it is good at that gesture,
    /// must agree: alone, either of them now and then takes a resting hand for something.
    /// </summary>
    private bool Is(string gesture, bool rule) => rule && (Model is null || !Model.Trusts(gesture) || Seen == gesture
        || gesture == "fist" && Seen is null); // an odd-looking fist must still stop everything

    /// <summary>Two fingers up, clearly and on purpose. Hard to start by accident; a blurred frame or two does not end it.</summary>
    private bool Scrolling(double[] fingers)
    {
        if (Laser) return false; // there a pinch pushes the page, and two fingers up is how many people simply point
        double up = Math.Min(fingers[0], fingers[1]), folded = Math.Max(fingers[2], fingers[3]);
        if (_scrolling)
        {
            _scrollLapse = Is("two", up > FingerUp - 0.1 && folded < FingerUp && up > folded) ? 0 : _scrollLapse + 1;
            if (_scrollLapse >= Settle) EndScroll();
            return _scrolling;
        }
        var clear = Is("two", up > FingerUp && folded < FingerFold + 0.2 * (FingerUp - FingerFold) && up - folded > ScrollContrast) && _handSpeed < ScrollArmSpeed;
        _scrollFrames = clear ? _scrollFrames + 1 : 0;
        if (_scrollFrames < ScrollSettle) return false;
        return _scrolling = true;
    }

    private void EndScroll()
    {
        _scrolling = false;
        _scrollFrames = _scrollLapse = 0;
        _scrollFromY = null;
        _scrollY.Reset();
        _scrollCarry = 0;
    }
    /// <summary>A finger is up when its tip is this much farther from the wrist than its middle joint.</summary>
    public double FingerUp { get; set; } = 1.15;
    /// <summary>A fist needs every finger folded past this: a relaxed, half-curled hand must not stop everything.</summary>
    public double FingerFold { get; set; } = 1.0;

    /// <summary>
    /// Sweep (default): the hand moves the pointer the way a trackpad does, with acceleration - slow
    /// movements are fine-grained, a quick flick sweeps across the screen - so you never have to reach an
    /// exact spot in the air. The pointer stays where it is when the hand leaves the camera. Off: the
    /// hand's position in the camera maps straight to a screen position, as before.
    /// </summary>
    public bool Sweep { get; init; } = true;
    /// <summary>Screen travel per unit of hand travel (across the active box) when moving slowly.</summary>
    public double SweepGainSlow { get; set; } = 0.8;
    /// <summary>Same, at full speed.</summary>
    public double SweepGainFast { get; set; } = 1.8;
    /// <summary>Hand speed (active-box widths per second) where acceleration starts, and where it is full.</summary>
    public double SweepSlowSpeed { get; init; } = 0.25;
    public double SweepFastSpeed { get; init; } = 2.0;
    /// <summary>
    /// The still margin (active-box units): the pointer is on a short leash to the hand. Wobble inside the
    /// leash moves nothing; past it the pointer follows exactly, however slowly the hand goes. There is no
    /// stopped state to break out of, so slow, fine aiming never sticks and then jumps.
    /// </summary>
    public double StillMargin { get; set; } = 0.01;
    /// <summary>The usual apparent hand size (0 = not measured): nearer or further, the same movement goes as far.</summary>
    public double HandSize { get; set; }
    private double _size;
    private (double X, double Y)? _leash;

    internal static OneEuro SweepFilter(double steadiness) => new(minCutoff: Cutoff(steadiness), beta: 6);
    private static double Cutoff(double steadiness) => 3 * Math.Pow(0.25, Math.Clamp(steadiness, 0, 1)); // 3 Hz raw .. 0.75 Hz very steady

    /// <summary>Take on a person's settings and calibration. Call between frames; nothing jumps.</summary>
    public void Apply(HandProfile p)
    {
        double speed = Math.Clamp(p.Speed, 0.1, 5), accel = Math.Clamp(p.Acceleration, 0, 1), steady = Math.Clamp(p.Steadiness, 0, 1);
        // A comfortable sweep crosses the screen once; acceleration spreads slow and fast around that.
        var mid = speed / (p.Reach > 0 ? p.Reach : 1);
        SweepGainSlow = mid * (1 - 0.6 * accel);
        SweepGainFast = mid * (1 + 1.2 * accel);
        StillMargin = (p.Noise > 0 ? Math.Clamp(2.5 * p.Noise, 0.002, 0.02) : 0.01) * (0.5 + steady);
        _sx.MinCutoff = _sy.MinCutoff = Cutoff(steady);
        HandSize = p.HandSize;
        ScrollSpeed = Math.Clamp(p.ScrollSpeed, 0.1, 5);
        var d = new GestureRecognizer();
        PinchOn = p.PinchOn > 0 ? p.PinchOn : d.PinchOn;
        PinchOff = p.PinchOff > 0 ? p.PinchOff : d.PinchOff;
        RightPinchOn = p.RightPinchOn > 0 ? p.RightPinchOn : d.RightPinchOn;
        FingerUp = p.FingerUp > 0 ? p.FingerUp : d.FingerUp;
        FingerFold = p.FingerFold > 0 ? p.FingerFold : d.FingerFold;
    }
    private double _px = 0.5, _py = 0.5;
    private DateTime _sweepAt;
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
        void Touched(GestureKind k, double x, double y, MouseButton b, int n, double dx, double dy) =>
            events.Add(new GestureEvent(k, x, y, b, n, ++_seq, k is GestureKind.Pan or GestureKind.PanEnd ? dx * ScrollSpeed : 0, k is GestureKind.Pan or GestureKind.PanEnd ? dy * ScrollSpeed : 0));
        if (hand is null)
        {
            if (_inking) { Emit(GestureKind.InkUp, LastX, LastY); _inking = false; }
            if (_leftDown) { Emit(GestureKind.Up, LastX, LastY); _leftDown = false; }
            _touch.Cancel(Touched);
            _dotX = _dotY = -1;
            ForgetPoint();
            _rightPinch = false; // a right click is made by letting go, not by leaving
            if (_pose != "" || LastX >= 0) Emit(GestureKind.Lost, LastX, LastY);
            _pose = "";
            EndScroll();
            _still = null;
            _fx.Reset(); _fy.Reset(); _sx.Reset(); _sy.Reset(); _leash = null; _size = 0;
            _lastPinch = double.MaxValue;
            _leftFrames = _rightFrames = 0; _candidate = ""; _candidateFrames = 0; _speedFrom = null; _handSpeed = 0;
            _sweepSpeed = 0; // the pointer stays put; the next hand picks up from here
            LastX = LastY = -1;
            return events;
        }

        var p = hand.Points;
        double W = frameWidth, H = frameHeight;
        double X(int i) => (Mirror ? W - p[i].X : p[i].X) / W;
        double Y(int i) => p[i].Y / H;
        double D(int a, int b) => Math.Sqrt(Math.Pow((p[a].X - p[b].X) / W, 2) + Math.Pow((p[a].Y - p[b].Y) / H, 2));
        var f = HandFeatures.From(hand, W, H, Mirror);
        var scale = f.Size; // hand size, so distance from the camera does not matter

        // Where: the knuckles, mapped from the active box to the screen, smoothed.
        double rawX = f.X, rawY = f.Y;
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
        // A pinch has the fingertip held out from the palm; in a fist the thumb also touches a curled
        // index finger, so without this a fist would click.
        bool Reaching(int tip, int mcp) => D(Hand.Wrist, tip) > D(Hand.Wrist, mcp) * 1.25;
        var pinchIndex = Reaching(Hand.IndexTip, Hand.IndexMcp) ? f.PinchIndex : double.MaxValue;
        var pinchMiddle = Reaching(Hand.MiddleTip, Hand.MiddleMcp) ? f.PinchMiddle : double.MaxValue;
        double sx, sy;
        if (Laser)
        {
            // The fingertip itself: the pointer is where you point.
            (sx, sy) = Point(Math.Clamp((X(Hand.IndexTip) - ax0) / (ax1 - ax0), 0, 1), Math.Clamp((Y(Hand.IndexTip) - ay0) / (ay1 - ay0), 0, 1),
                Math.Min(f.PinchIndex, f.PinchMiddle), (_rightPinch ? f.PinchMiddle : f.PinchIndex) > (PinchOn + PinchOff) / 2, hand.At);
            _px = sx; _py = sy; // the ordinary pointer takes over from here
            _leash = null;
        }
        else if (Sweep)
        {
            // Relative: smoothed hand position in box units (not clamped, so the camera's edge is no wall).
            var bx = _sx.Filter((rawX - ax0) / (ax1 - ax0), hand.At);
            var by = _sy.Filter((rawY - ay0) / (ay1 - ay0), hand.At);
            if (_leash is { } at)
            {
                double ddx = bx - at.X, ddy = by - at.Y, far = Math.Sqrt(ddx * ddx + ddy * ddy);
                var pull = far > StillMargin ? (far - StillMargin) / far : 0; // only what is past the leash
                _leash = (at.X + ddx * pull, at.Y + ddy * pull);
                // Leaning in makes the hand look bigger and its movements longer: take that back out.
                _size = _size <= 0 ? f.Size : _size + (f.Size - _size) * 0.05;
                var nearer = HandSize > 0 ? Math.Clamp(HandSize / _size, 0.5, 2) : 1;
                var (mx, my) = SweepMove(ddx * pull * nearer, ddy * pull * nearer, (hand.At - _sweepAt).TotalSeconds);
                // Closing a pinch nudges the knuckles; the pointer holds still until the button is down
                // (Skydive presses only where the pointer has arrived). Held, it moves again: a drag.
                var closing = !_leftDown && !_rightPinch && _lastPinch < PinchOff;
                if (!closing && !_scrolling && _scrollFrames == 0) // scrolling, or about to: the pointer is parked
                {
                    _px = Math.Clamp(_px + mx, 0, 1);
                    _py = Math.Clamp(_py + my, 0, 1);
                }
            }
            else _leash = (bx, by);
            _sweepAt = hand.At;
            sx = _px; sy = _py;
        }
        else
        {
            sx = Math.Clamp(_fx.Filter(Math.Clamp((rawX - ax0) / (ax1 - ax0), 0, 1), hand.At), 0, 1);
            sy = Math.Clamp(_fy.Filter(Math.Clamp((rawY - ay0) / (ay1 - ay0), 0, 1), hand.At), 0, 1);
        }

        // What: fingers up or folded (tip farther from the wrist than its middle joint), and pinches.
        bool index = f.Fingers[0] > FingerUp, middle = f.Fingers[1] > FingerUp, ring = f.Fingers[2] > FingerUp, pinky = f.Fingers[3] > FingerUp;
        Seen = Model?.See(hand);
        var fist = Is("fist", f.Fingers.Max() < FingerFold);
        bool thumb = D(Hand.ThumbTip, Hand.PinkyMcp) > D(Hand.ThumbIp, Hand.PinkyMcp) * 1.1;
        var palm = Is("palm", index && middle && ring && pinky && thumb);
        // Fingers close enough to click, but the hand is plainly resting or doing something else: no click.
        bool MayPinch(string which) => Model is null || !Model.Trusts(which) || Seen is null or "pinch" or "pinch-middle";
        _lastPinch = Math.Min(pinchIndex, pinchMiddle);

        // Thumb, index and middle together is a click too (many people pinch like that): the index finger decides, and
        // the middle-finger pinch needs the index finger well clear.
        // Left button: thumb + index, with hysteresis so a shaky pinch does not click twice.
        if (Laser)
        {
            // A finger on glass: what the pinch means depends on what it does.
            Pt thumbTip = p[Hand.ThumbTip], indexTip = p[Hand.IndexTip];
            double mx = (thumbTip.X + indexTip.X) / 2 / W, my = (thumbTip.Y + indexTip.Y) / 2 / H;
            (double, double) Finger() => (_mx.Filter(((Mirror ? 1 - mx : mx) - ax0) / (ax1 - ax0), hand.At), _my.Filter((my - ay0) / (ay1 - ay0), hand.At));
            if (_touch.Active)
            {
                var apart = f.PinchIndex > (PinchOn + PinchOff) / 2;
                _apartFrames = apart ? _apartFrames + 1 : 0;
                _touch.Move(Finger(), apart, hand.At, Touched);
                if (f.PinchIndex > PinchOff || _apartFrames >= 2) _touch.End(hand.At, Touched);
                (sx, sy) = _touch.Dot;
                _held = (sx, sy); // afterwards the dot slides back under the fingertip
            }
            else if (!_inking && (_leftFrames = MayPinch("pinch") && pinchIndex < PinchOn ? _leftFrames + 1 : 0) >= 2)
            {
                _leftFrames = _apartFrames = 0;
                _mx.Reset(); _my.Reset();
                _touch.Begin(PressPoint(), Finger(), hand.At, Touched);
                (sx, sy) = _touch.Dot;
                _held = (sx, sy);
            }
        }
        else if (!_leftDown && !_inking && (_leftFrames = MayPinch("pinch") && pinchIndex < PinchOn ? _leftFrames + 1 : 0) >= Settle) { _leftDown = true; _leftFrames = 0; Emit(GestureKind.Down, sx, sy); }
        else if (_leftDown && pinchIndex > PinchOff && D(Hand.ThumbTip, Hand.IndexTip) / scale > PinchOff) { _leftDown = false; Emit(GestureKind.Up, sx, sy); }
        // Right click: thumb + middle, on release. With the laser on it draws instead, for as long as it is held.
        if (!_leftDown && !_touch.Active && !_rightPinch && (_rightFrames = MayPinch("pinch-middle") && pinchMiddle < RightPinchOn && pinchIndex > PinchOff ? _rightFrames + 1 : 0) >= Settle) 
        {
            _rightPinch = true; _rightFrames = 0;
            if (Laser) { (sx, sy) = PressPoint(); _inking = true; Emit(GestureKind.InkDown, sx, sy); }
        }
        else if (_rightPinch && pinchMiddle > PinchOff)
        {
            _rightPinch = false;
            if (_inking) { _inking = false; Emit(GestureKind.InkUp, sx, sy); }
            else
            {
                Emit(GestureKind.Down, sx, sy, MouseButton.Right);
                Emit(GestureKind.Up, sx, sy, MouseButton.Right);
            }
        }

        // The rock sign (index + pinky up, middle + ring folded) held: laser mode on / off.
        var rock = Is("rock", index && pinky && !middle && !ring);
        if (rock && !_touch.Active && (!Laser || RockTurnsOff || _pose == "rock"))
        {
            if (_pose != "rock") { _pose = "rock"; _poseSince = hand.At; _poseFired = false; }
            else if (!_poseFired && hand.At - _poseSince >= SwitchHoldFor)
            {
                _poseFired = true;
                if (_leftDown) { _leftDown = false; Emit(GestureKind.Up, sx, sy); }
                if (_inking) { _inking = false; Emit(GestureKind.InkUp, LastX, LastY); }
                _rightPinch = false;
                Laser = !Laser;
                ForgetPoint();
                if (!Laser) Emit(GestureKind.LaserOff, sx, sy);
            }
            return events;
        }

        var pinching = _leftDown || _rightPinch || _touch.Active;
        if (pinching) EndScroll();
        var pose = pinching ? "pinch"
            : Scrolling(f.Fingers) ? "two"
            : Settled(palm ? "palm"
                : fist ? "fist"
                : Is("point", index && !middle && !ring && !pinky) ? "point"
                : "other");
        if (pose != _pose) { _pose = pose; _poseSince = hand.At; _poseFired = false; _still = null; _pointFired = false; }

        // The dot sits on the pointer, and is kept alive while a hand is in view (the other end lets it fade without news).
        if (Laser && (_dotX < 0 || Math.Abs(sx - _dotX) > 0.0005 || Math.Abs(sy - _dotY) > 0.0005 || hand.At - _laserAt > TimeSpan.FromMilliseconds(500)))
        {
            _laserAt = hand.At;
            (_dotX, _dotY) = (sx, sy);
            Emit(GestureKind.Laser, sx, sy);
        }

        if (pose == "two")
        {
            // Scrolling: the pointer stays where it was; hand height drives the wheel, on a short leash so
            // a shaky hand does not scroll back and forth, and further for a quicker stroke.
            var y = _scrollY.Filter(rawY, hand.At);
            if (_scrollFromY is not { } fromY) { _scrollFromY = y; _scrollAt = hand.At; return events; }
            var dt = Math.Max((hand.At - _scrollAt).TotalSeconds, 1e-3);
            _scrollAt = hand.At;
            var past = Math.Sign(fromY - y) * Math.Max(0, Math.Abs(fromY - y) - ScrollMargin);
            _scrollFromY = fromY - past;
            var quick = Math.Clamp((Math.Abs(past) / dt - 0.3) / 1.2, 0, 1);
            var travel = past / ScrollStep * ScrollSpeed * (1 + 1.5 * quick) + _scrollCarry;
            var notches = Math.Clamp((int)Math.Truncate(travel), -10, 10);
            _scrollCarry = travel - Math.Truncate(travel);
            if (notches != 0) Emit(GestureKind.Scroll, LastX < 0 ? sx : LastX, LastY < 0 ? sy : LastY, n: notches);
            return events;
        }
        // Palm and fist only count held still: an open hand sweeping the pointer is not a pause.
        if (pose is "palm" or "fist" && _handSpeed > StillSpeed) _poseSince = hand.At;
        if (!_poseFired && (pose is "palm" or "fist") && hand.At - _poseSince >= Hold(pose))
        {
            _poseFired = true;
            Emit(pose == "palm" ? GestureKind.Pause : GestureKind.Stop, sx, sy);
        }

        if (pose == "point" && !Laser) // with the laser on, one finger up is just how you point
        {
            // Held still for a moment: point it out to Claude.
            if (_still is null || Math.Abs(sx - _still.Value.X) > 0.015 || Math.Abs(sy - _still.Value.Y) > 0.015) { _still = (sx, sy, hand.At); _pointFired = false; }
            else if (!_pointFired && hand.At - _still.Value.At >= PointFor) { _pointFired = true; Emit(GestureKind.Point, sx, sy); }
        }

        if (_touch.Active && !_touch.Dragging) return events; // the finger is on the page: the mouse waits where it touched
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
