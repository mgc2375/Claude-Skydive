namespace ClaudeSkydive.Gestures;

/// <summary>
/// A pinch as a finger on glass (laser mode). What it means is decided by what it does, as on a tablet:
/// let go at once = tap; moved = the page under it moves along, and glides on after a flick; held still
/// first, then moved = picks up and drags; held still and let go = long press (right click).
/// Positions are screen fractions. The finger is where thumb and index meet, which barely shifts when they
/// open or close, so letting go does not nudge anything.
/// </summary>
public sealed class TouchPinch
{
    private enum Phase { Up, Touching, Panning, Held, Dragging }

    /// <summary>A finger wobbles this much without meaning to move.</summary>
    public double Slop { get; init; } = 0.018;
    /// <summary>Held still this long, it picks up (or long-presses) instead of tapping or pushing the page.</summary>
    public TimeSpan HoldFor { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>Screens per second a flick must reach for the page to glide on.</summary>
    public double FlickSpeed { get; init; } = 0.25;

    private Phase _phase;
    private (double X, double Y) _at, _from, _last;
    private DateTime _since;
    private bool _across = true, _along = true;
    private readonly List<(DateTime At, double X, double Y)> _path = new();
    private (double X, double Y, DateTime At)? _tapped;

    public bool Active => _phase != Phase.Up;
    /// <summary>The mouse is held down and goes with the finger.</summary>
    public bool Dragging => _phase == Phase.Dragging;
    /// <summary>Where the finger is on the glass: the dot.</summary>
    public (double X, double Y) Dot { get; private set; }

    public delegate void Out(GestureKind kind, double x, double y, MouseButton button = MouseButton.Left, int n = 0, double dx = 0, double dy = 0);

    /// <param name="at">What it touches.</param>
    /// <param name="finger">The finger now, in any frame of reference: only its movement counts.</param>
    public void Begin((double X, double Y) at, (double X, double Y) finger, DateTime now, Out emit)
    {
        // The second tap of a double tap lands on the first one, or it would not count as double.
        if (_tapped is { } t && now - t.At < TimeSpan.FromMilliseconds(800) && Far(at.X - t.X, at.Y - t.Y) < 0.03) at = (t.X, t.Y);
        _phase = Phase.Touching;
        _at = Dot = at;
        _from = _last = finger;
        _since = now;
        _path.Clear();
        _path.Add((now, finger.X, finger.Y));
        emit(GestureKind.Touch, at.X, at.Y, n: 1);
    }

    /// <param name="opening">The fingers are coming apart: stay put until it is clear whether they let go.</param>
    public void Move((double X, double Y) finger, bool opening, DateTime now, Out emit)
    {
        if (!Active || opening) return;
        _path.RemoveAll(p => now - p.At > TimeSpan.FromMilliseconds(300));
        _path.Add((now, finger.X, finger.Y));
        double dx = finger.X - _from.X, dy = finger.Y - _from.Y, far = Far(dx, dy);
        if (_phase is Phase.Touching or Phase.Held && far > Slop)
        {
            // From here it moves exactly with the finger; the wobble allowance is taken off so nothing jumps.
            _from = _last = (_from.X + dx * Slop / far, _from.Y + dy * Slop / far);
            if (_phase == Phase.Held) { _phase = Phase.Dragging; emit(GestureKind.Down, _at.X, _at.Y); }
            else
            {
                // Mostly straight up, down or sideways means exactly that.
                _phase = Phase.Panning;
                _across = Math.Abs(dx) * 2 > Math.Abs(dy);
                _along = Math.Abs(dy) * 2 > Math.Abs(dx);
            }
        }
        else if (_phase == Phase.Touching && now - _since >= HoldFor)
        {
            _phase = Phase.Held;
            emit(GestureKind.Touch, _at.X, _at.Y, n: 2);
        }
        if (_phase is not (Phase.Panning or Phase.Dragging)) return;
        Dot = (Math.Clamp(_at.X + finger.X - _from.X, 0, 1), Math.Clamp(_at.Y + finger.Y - _from.Y, 0, 1));
        if (_phase == Phase.Panning)
        {
            double mx = _across ? finger.X - _last.X : 0, my = _along ? finger.Y - _last.Y : 0;
            if (mx != 0 || my != 0) emit(GestureKind.Pan, _at.X, _at.Y, dx: mx, dy: my);
        }
        _last = finger;
    }

    /// <summary>Let go.</summary>
    public void End(DateTime now, Out emit)
    {
        switch (_phase)
        {
            case Phase.Touching:
                emit(GestureKind.Down, _at.X, _at.Y);
                emit(GestureKind.Up, _at.X, _at.Y);
                _tapped = (_at.X, _at.Y, now);
                break;
            case Phase.Held:
                emit(GestureKind.Down, _at.X, _at.Y, MouseButton.Right);
                emit(GestureKind.Up, _at.X, _at.Y, MouseButton.Right);
                break;
            case Phase.Dragging:
                emit(GestureKind.Up, Dot.X, Dot.Y);
                break;
            case Phase.Panning:
                var (vx, vy) = Speed();
                emit(GestureKind.PanEnd, _at.X, _at.Y, dx: _across ? vx : 0, dy: _along ? vy : 0);
                break;
        }
        Lift(emit);
    }

    /// <summary>The hand left the camera: let go of everything and do nothing else.</summary>
    public void Cancel(Out emit)
    {
        if (_phase == Phase.Dragging) emit(GestureKind.Up, Dot.X, Dot.Y);
        if (_phase == Phase.Panning) emit(GestureKind.PanEnd, _at.X, _at.Y);
        Lift(emit);
    }

    private void Lift(Out emit)
    {
        if (Active) emit(GestureKind.Touch, Dot.X, Dot.Y, n: 0);
        _phase = Phase.Up;
    }

    /// <summary>How fast the finger was going over the last tenth of a second before it opened.</summary>
    private (double, double) Speed()
    {
        var end = _path[^1];
        var start = _path.LastOrDefault(p => end.At - p.At >= TimeSpan.FromMilliseconds(90));
        if (start == default) start = _path[0];
        var dt = (end.At - start.At).TotalSeconds;
        if (dt < 0.02) return (0, 0);
        double vx = (end.X - start.X) / dt, vy = (end.Y - start.Y) / dt;
        return Far(vx, vy) < FlickSpeed ? (0, 0) : (Math.Clamp(vx, -5, 5), Math.Clamp(vy, -5, 5));
    }

    private static double Far(double x, double y) => Math.Sqrt(x * x + y * y);
}
