namespace ClaudeSkydive.Gestures;

/// <summary>Where the head points on the remote screen: 0..1 across the PC's picture, as the glasses report it.</summary>
public readonly record struct Gaze(double U, double V, bool OnScreen, DateTime At);

/// <summary>What the pointer is doing, for the glasses' aim dot.</summary>
public enum AimState { Hover = 0, Held = 1, Laser = 2, HandOnly = 3 }

/// <summary>
/// Look and pinch. The head aims, the hand fine-tunes and clicks:
/// <list type="bullet">
/// <item>While a hand is in view, the pointer is the gaze point plus a small offset from the hand
///   (<see cref="FineGain"/> of the hand's travel). The hand's position when you look somewhere new is
///   the zero of that offset, so you look, then nudge.</item>
/// <item>The gaze point holds still inside <see cref="FixRadius"/>, so head tremor does not shake the
///   pointer; past it, it follows the head.</item>
/// <item>From a pinch (or ink) until it lets go, the gaze is ignored: the press lands where you aimed and a
///   drag follows the hand alone (<see cref="DragGain"/>), however the head moves.</item>
/// <item>No fresh gaze (glasses off, looking away from the screen): the plain hand mapping, exactly as
///   without the glasses.</item>
/// </list>
/// It rewrites only the X and Y of the recognizer's events, so every safety rule downstream (release on
/// loss, pause, stop) is untouched. It adds a Move when the gaze moves the pointer while the hand is
/// still; with no hand in view it adds nothing, so looking around never pauses the agents.
/// </summary>
public sealed class LookAndPinch
{
    public double FineGain { get; init; } = 0.35;
    public double DragGain { get; init; } = 1.0;
    public double FixRadius { get; init; } = 0.012;
    /// <summary>A gaze jump this far re-zeros the hand offset: you looked somewhere else.</summary>
    public double SaccadeReset { get; init; } = 0.08;
    public TimeSpan Stale { get; init; } = TimeSpan.FromMilliseconds(300);

    private (double U, double V)? _fix;
    private (double X, double Y)? _handRef;
    private (double PX, double PY, double HX, double HY)? _held;
    private (double X, double Y) _pointer = (-1, -1);
    private bool _laser;

    public (double X, double Y) Pointer => _pointer;
    public AimState State { get; private set; } = AimState.HandOnly;
    public bool HasPointer => _pointer.X >= 0;

    /// <param name="events">This frame's events from <see cref="GestureRecognizer.Next"/>.</param>
    /// <param name="handX">The hand's own 0..1 position this frame (the recognizer's LastX), or below 0 when no hand.</param>
    public IReadOnlyList<GestureEvent> Map(IReadOnlyList<GestureEvent> events, double handX, double handY, Gaze? gaze, DateTime now)
    {
        foreach (var e in events)
        {
            if (e.Kind == GestureKind.Laser) _laser = true;
            if (e.Kind == GestureKind.LaserOff) _laser = false;
        }
        var hand = handX >= 0 ? (handX, handY) : ((double, double)?)null;
        // The hand's position as the events see it: laser events carry the fingertip, others the knuckles.
        var handPos = events.LastOrDefault(e => e.Kind is GestureKind.Move or GestureKind.Laser) is { } last ? (last.X, last.Y) : hand;
        var fresh = gaze is { OnScreen: true } g && now - g.At <= Stale ? g : (Gaze?)null;

        var output = new List<GestureEvent>(events.Count + 1);
        var before = _pointer;
        foreach (var e in events)
        {
            if (e.Kind is GestureKind.Pan or GestureKind.PanEnd or GestureKind.Touch)
            {
                output.Add(e); // these say themselves where they are
                continue;
            }
            var at = handPos ?? (e.X, e.Y);
            if (e.Kind is GestureKind.Down or GestureKind.InkDown)
            {
                var p = Aim((e.X, e.Y), fresh);
                _held = (p.X, p.Y, e.X, e.Y);
                output.Add(e with { X = p.X, Y = p.Y });
                continue;
            }
            if (e.Kind is GestureKind.Up or GestureKind.InkUp)
            {
                var p = _held is null ? Aim(at, fresh) : Dragged(e.X, e.Y);
                output.Add(e with { X = p.X, Y = p.Y });
                Release(e.X, e.Y);
                continue;
            }
            if (e.Kind == GestureKind.Lost)
            {
                output.Add(HasPointer ? e with { X = _pointer.X, Y = _pointer.Y } : e);
                _held = null; _handRef = null;
                continue;
            }
            if (e.Kind is GestureKind.Move or GestureKind.Laser)
            {
                var p = _held is null ? Aim((e.X, e.Y), fresh) : Dragged(e.X, e.Y);
                output.Add(e with { X = p.X, Y = p.Y });
                continue;
            }
            // Scroll, Point, Pause, Stop, LaserOff: where the pointer is now.
            var q = HasPointer ? _pointer : Aim(at, fresh);
            output.Add(e with { X = q.X, Y = q.Y });
        }

        // The hand held still but the head moved the aim: one Move (or Laser) to the new spot.
        if (hand is { } h && _held is null && fresh is not null && !output.Any(e => e.Kind is GestureKind.Move or GestureKind.Laser))
        {
            var p = Aim(h, fresh);
            if (before.X < 0 || Math.Abs(p.X - before.X) > 0.0008 || Math.Abs(p.Y - before.Y) > 0.0008)
                output.Add(new GestureEvent(_laser ? GestureKind.Laser : GestureKind.Move, p.X, p.Y));
        }
        if (hand is null && _held is null) _handRef = null;
        State = _held is not null ? AimState.Held : _laser ? AimState.Laser : fresh is null ? AimState.HandOnly : AimState.Hover;
        return output;
    }

    private (double X, double Y) Aim((double X, double Y) hand, Gaze? gaze)
    {
        if (gaze is not { } g)
        {
            _fix = null; _handRef = null;
            return _pointer = hand;
        }
        if (_fix is not { } f)
        {
            _fix = (g.U, g.V);
            _handRef = hand;
        }
        else
        {
            var dx = g.U - f.U; var dy = g.V - f.V;
            var d = Math.Sqrt(dx * dx + dy * dy);
            if (d > SaccadeReset) { _fix = (g.U, g.V); _handRef = hand; }
            else if (d > FixRadius) _fix = (g.U - dx / d * FixRadius, g.V - dy / d * FixRadius); // drag the fixation along
        }
        _handRef ??= hand;
        var (fx, fy) = _fix!.Value;
        var (rx, ry) = _handRef.Value;
        return _pointer = (Math.Clamp(fx + (hand.X - rx) * FineGain, 0, 1), Math.Clamp(fy + (hand.Y - ry) * FineGain, 0, 1));
    }

    private (double X, double Y) Dragged(double handX, double handY)
    {
        var (px, py, hx, hy) = _held!.Value;
        return _pointer = (Math.Clamp(px + (handX - hx) * DragGain, 0, 1), Math.Clamp(py + (handY - hy) * DragGain, 0, 1));
    }

    /// <summary>After a press: the pointer stays where the drag left it, so nothing jumps on release.</summary>
    private void Release(double handX, double handY)
    {
        _held = null;
        if (_fix is { } f && FineGain > 0)
            _handRef = (handX - (_pointer.X - f.U) / FineGain, handY - (_pointer.Y - f.V) / FineGain);
    }
}
