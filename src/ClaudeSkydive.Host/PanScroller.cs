namespace ClaudeSkydive.Host;

/// <summary>
/// A page pushed by a finger: it follows the finger smoothly between the camera's frames, and after a flick
/// glides on and slows down as on a tablet. Pixels in, whole pixels out, nothing lost to rounding.
/// </summary>
public sealed class PanScroller
{
    private double _dueX, _dueY, _speedX, _speedY, _restX, _restY;
    /// <summary>Seconds to catch up with the finger: just enough to turn 30 steps a second into one movement.</summary>
    public double Follow { get; init; } = 0.02;
    /// <summary>Seconds in which a gliding page loses most of its speed.</summary>
    public double Glide { get; init; } = 0.45;

    public bool Idle => Math.Abs(_dueX) + Math.Abs(_dueY) < 0.5 && _speedX == 0 && _speedY == 0;

    public void Push(double x, double y) { _speedX = _speedY = 0; _dueX += x; _dueY += y; }
    public void Fling(double x, double y) { _speedX = x; _speedY = y; }
    /// <summary>A finger back on the glass stops it dead.</summary>
    public void Stop() { _dueX = _dueY = _speedX = _speedY = _restX = _restY = 0; }

    public (int X, int Y) Step(double seconds)
    {
        var k = 1 - Math.Exp(-seconds / Follow);
        var keep = Math.Exp(-seconds / Glide);
        double x = _dueX * k, y = _dueY * k;
        _dueX -= x; _dueY -= y;
        x += _speedX * Glide * (1 - keep) + _restX; y += _speedY * Glide * (1 - keep) + _restY;
        _speedX *= keep; _speedY *= keep;
        if (Math.Abs(_speedX) + Math.Abs(_speedY) < 25) _speedX = _speedY = 0;
        var (ix, iy) = ((int)Math.Truncate(x), (int)Math.Truncate(y));
        (_restX, _restY) = (x - ix, y - iy);
        return (ix, iy);
    }
}
