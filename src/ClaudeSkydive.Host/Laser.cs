namespace ClaudeSkydive.Host;

/// <summary>What the laser overlay draws now: the dot, its fading trail, and ink strokes (alpha 1 = fresh, 0 = gone).</summary>
public sealed record LaserFrame(PointPx? Dot, IReadOnlyList<(PointPx At, float Alpha)> Trail, IReadOnlyList<(IReadOnlyList<PointPx> Points, float Alpha)> Ink)
{
    public static readonly LaserFrame Empty = new(null, Array.Empty<(PointPx, float)>(), Array.Empty<(IReadOnlyList<PointPx>, float)>());
    /// <summary>The finger: 0 off the glass, 1 on it, 2 held (ready to drag).</summary>
    public int Touch { get; init; }
    public bool IsEmpty => Dot is null && Trail.Count == 0 && Ink.Count == 0;
}

/// <summary>Draws laser frames on this machine's screen (Windows: a click-through window; macOS: libskydive).</summary>
public interface ILaserOverlay
{
    void Show(LaserFrame frame);
}

/// <summary>
/// The laser pointer's state: where the dot is, the trail behind it (fading over TrailLife), and ink drawn
/// while pinching (fading InkLife after the stroke ends). The dot goes after DotLife without news.
/// </summary>
public sealed class LaserModel
{
    private readonly object _gate = new();
    private readonly List<(PointPx At, DateTime T)> _trail = new();
    private readonly List<(List<PointPx> Points, DateTime? Ended)> _ink = new();
    private PointPx? _dot;
    private DateTime _dotAt;
    private int _touch;

    public void Touch(int how) { lock (_gate) _touch = how; }

    public TimeSpan TrailLife { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan InkLife { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan DotLife { get; init; } = TimeSpan.FromSeconds(1.5);
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    public void Move(PointPx p)
    {
        lock (_gate)
        {
            var now = Clock();
            _dot = p;
            _dotAt = now;
            _trail.Add((p, now));
            if (_ink.Count > 0 && _ink[^1].Ended is null) _ink[^1].Points.Add(p);
        }
    }

    public void InkDown(PointPx p)
    {
        lock (_gate) _ink.Add((new List<PointPx> { p }, null));
    }

    public void InkUp()
    {
        lock (_gate)
            if (_ink.Count > 0 && _ink[^1].Ended is null) _ink[^1] = (_ink[^1].Points, Clock());
    }

    public void Off()
    {
        lock (_gate) { _dot = null; _touch = 0; _trail.Clear(); InkUpLocked(); }
    }

    private void InkUpLocked()
    {
        if (_ink.Count > 0 && _ink[^1].Ended is null) _ink[^1] = (_ink[^1].Points, Clock());
    }

    public LaserFrame Snapshot()
    {
        lock (_gate)
        {
            var now = Clock();
            _trail.RemoveAll(t => now - t.T > TrailLife);
            _ink.RemoveAll(i => i.Ended is { } e && now - e > InkLife);
            if (_dot is not null && now - _dotAt > DotLife) _dot = null;
            var trail = _trail.Select(t => (t.At, (float)Math.Clamp(1 - (now - t.T) / TrailLife, 0, 1))).ToList();
            var ink = _ink.Select(i => ((IReadOnlyList<PointPx>)i.Points.ToList(),
                i.Ended is { } e ? (float)Math.Clamp(1 - (now - e) / InkLife, 0, 1) : 1f)).ToList();
            return new LaserFrame(_dot, trail, ink) { Touch = _touch };
        }
    }
}
