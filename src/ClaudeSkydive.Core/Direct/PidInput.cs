namespace ClaudeSkydive.Direct;

/// <summary>The app whose window is under a point.</summary>
/// <summary>The app (and its window) under a point. macOS needs the window number on each mouse event, or the app may drop it.</summary>
public sealed record AppTarget(int Pid, string App, long Window = 0);

public enum AppMouse { Move, Down, Up, Drag }

[Flags]
public enum AppMods { None = 0, Shift = 1, Control = 2, Alt = 4, Command = 8 }

/// <summary>
/// Events straight into one app's own event queue (macOS: CGEventPostToPid). The real cursor does
/// not move; each event carries its own location, which is what the app's controls read.
/// </summary>
public interface IAppEvents
{
    AppTarget? At(PointPx p);
    /// <summary>Can this app take events this way (it may refuse: secure input, the login window)? Null = yes.</summary>
    string? Refuses(AppTarget app);
    void Mouse(AppTarget app, AppMouse kind, PointPx p, MouseButton button, int clickCount, AppMods mods);
    void Scroll(AppTarget app, PointPx p, int dy, int dx, AppMods mods);
    /// <summary>A key by Windows virtual-key code (the platform maps it), down or up.</summary>
    void Key(AppTarget app, ushort vk, bool down, AppMods mods);
    void Text(AppTarget app, string text);
}

/// <summary>
/// Hands working in apps without the shared cursor (macOS). An app takes one hand's gesture at a
/// time, because a Cocoa app tracks one mouse: a drag in its tracking loop would swallow another
/// hand's clicks. Different apps run in parallel, and inside one app, gestures are short and take
/// turns at gesture granularity (microseconds of locking). For many hands inside one window at once,
/// use the accessibility layer (ui steps), which has no such limit.
/// </summary>
public sealed class PidInput : IDirectRoute
{
    private readonly IAppEvents _apps;
    private readonly Dictionary<int, SemaphoreSlim> _locks = new();
    private readonly Dictionary<int, HandState> _hands = new();
    private readonly object _gate = new();

    public PidInput(IAppEvents apps) => _apps = apps;

    public Func<Gesture, CancellationToken, Task<Gesture>>? Resolve { get; set; }
    public int DragStepPx { get; init; } = 24;
    public int DragStepMs { get; init; } = 2;
    /// <summary>Between the clicks of a double click (the app counts clicks by the click count field, not timing).</summary>
    public int ClickGapMs { get; init; } = 0;

    private sealed class HandState
    {
        public PointPx Position;
        public AppTarget? Keyboard;
        /// <summary>The app a held button went down in: moves and the release go there.</summary>
        public AppTarget? DownIn;
        public MouseButton? Held;
        /// <summary>The app whose turn this hand keeps while it holds a button (press ... release).</summary>
        public int? HoldsTurnOf;
    }

    public bool Handles(Gesture g) => g is ClickGesture or PressGesture or ReleaseGesture or DragGesture or ScrollGesture
        or HoverGesture or TypeGesture or KeysGesture or MoveGesture or WaitGesture or SequenceGesture;

    private HandState State(int hand)
    {
        lock (_gate)
        {
            if (!_hands.TryGetValue(hand, out var s)) _hands[hand] = s = new HandState();
            return s;
        }
    }

    private SemaphoreSlim LockFor(int pid)
    {
        lock (_gate)
        {
            if (!_locks.TryGetValue(pid, out var l)) _locks[pid] = l = new SemaphoreSlim(1, 1);
            return l;
        }
    }

    private AppTarget Aim(PointPx p)
    {
        var app = _apps.At(p) ?? throw new NotDirectException($"no app window at {p}.");
        if (_apps.Refuses(app) is { } why) throw new NotDirectException(why);
        return app;
    }

    public async Task RunAsync(int hand, Gesture g, bool concurrent, CancellationToken ct)
    {
        var s = State(hand);
        if (g is not SequenceGesture && Sight.Targets.Has(g))
        {
            if (Resolve is null) throw new GestureException(ErrorCodes.Failed, "this computer has no local sight, so text and image targets are not available.");
            g = await Resolve(g, ct).ConfigureAwait(false);
        }
        switch (g)
        {
            case MoveGesture m: s.Position = new PointPx(m.X, m.Y); return;
            case WaitGesture w: await Task.Delay(w.Ms, ct).ConfigureAwait(false); return;
            case SequenceGesture seq:
                foreach (var step in seq.Steps) await RunAsync(hand, step, concurrent, ct).ConfigureAwait(false);
                return;
        }

        // Which app this gesture goes to, then that app's turn.
        var at = AimOf(g, s);
        var app = s.DownIn ?? (at is { } p0 ? Aim(p0) : s.Keyboard ?? throw new NotDirectException("no app has this hand's keyboard yet; click a field first."));
        var pid = app.Pid;
        var turn = LockFor(pid);
        // A hand holding a button keeps the app's turn until it lets go: the app is tracking it.
        if (s.HoldsTurnOf != pid) await turn.WaitAsync(ct).ConfigureAwait(false);
        var keep = false;
        try
        {
            await Do(s, app, g, ct).ConfigureAwait(false);
            keep = s.Held is not null;
        }
        finally
        {
            if (keep) s.HoldsTurnOf = pid;
            else { s.HoldsTurnOf = null; turn.Release(); }
        }
    }

    private static PointPx? AimOf(Gesture g, HandState s) => g switch
    {
        ClickGesture c => new PointPx(c.X, c.Y),
        PressGesture p => new PointPx(p.X, p.Y),
        ReleaseGesture r => r.X is { } x ? new PointPx(x, r.Y!.Value) : s.Position,
        DragGesture d => new PointPx(d.Path[0][0], d.Path[0][1]),
        ScrollGesture sc => new PointPx(sc.X, sc.Y),
        HoverGesture h => new PointPx(h.X, h.Y),
        TypeGesture { FocusX: { } fx } t => new PointPx(fx, t.FocusY!.Value),
        KeysGesture { FocusX: { } kx } k => new PointPx(kx, k.FocusY!.Value),
        _ => null,
    };

    private async Task Do(HandState s, AppTarget pid, Gesture g, CancellationToken ct)
    {
        switch (g)
        {
            case HoverGesture h:
                Move(s, pid, new PointPx(h.X, h.Y), AppMods.None);
                await Task.Delay(h.DwellMs, ct).ConfigureAwait(false);
                break;
            case ClickGesture c:
            {
                var p = new PointPx(c.X, c.Y);
                var mods = Mods(Keys.ParseModifiers(c.Modifiers));
                Move(s, pid, p, mods);
                for (var i = 1; i <= c.Count; i++)
                {
                    _apps.Mouse(pid, AppMouse.Down, p, c.Button, i, mods);
                    _apps.Mouse(pid, AppMouse.Up, p, c.Button, i, mods);
                    if (ClickGapMs > 0 && i < c.Count) await Task.Delay(ClickGapMs, ct).ConfigureAwait(false);
                }
                s.Keyboard = pid;
                break;
            }
            case PressGesture pr:
            {
                var p = new PointPx(pr.X, pr.Y);
                Move(s, pid, p, AppMods.None);
                _apps.Mouse(pid, AppMouse.Down, p, pr.Button, 1, AppMods.None);
                s.DownIn = pid;
                s.Held = pr.Button;
                s.Keyboard = pid;
                break;
            }
            case ReleaseGesture r:
            {
                var p = r.X is { } rx ? new PointPx(rx, r.Y!.Value) : s.Position;
                if (r.X is not null) Move(s, pid, p, AppMods.None);
                _apps.Mouse(pid, AppMouse.Up, p, r.Button, 1, AppMods.None);
                s.DownIn = null;
                s.Held = null;
                break;
            }
            case DragGesture d:
            {
                var mods = Mods(Keys.ParseModifiers(d.Modifiers));
                var points = d.Path.Select(q => new PointPx(q[0], q[1])).ToList();
                Move(s, pid, points[0], mods);
                _apps.Mouse(pid, AppMouse.Down, points[0], d.Button, 1, mods);
                s.DownIn = pid;
                s.Held = d.Button;
                try
                {
                    for (var i = 1; i < points.Count; i++)
                    {
                        var (from, to) = (points[i - 1], points[i]);
                        var steps = Math.Clamp(from.DistanceTo(to) / Math.Max(1, DragStepPx), 1, 64);
                        for (var k = 1; k <= steps; k++)
                        {
                            var p = new PointPx(from.X + (to.X - from.X) * k / steps, from.Y + (to.Y - from.Y) * k / steps);
                            _apps.Mouse(pid, AppMouse.Drag, p, d.Button, 1, mods);
                            s.Position = p;
                            if (DragStepMs > 0) await Task.Delay(DragStepMs, ct).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    // A drag always ends with its button up, whatever happened.
                    _apps.Mouse(pid, AppMouse.Up, s.Position, d.Button, 1, mods);
                    s.DownIn = null;
                    s.Held = null;
                }
                break;
            }
            case ScrollGesture sc:
            {
                var p = new PointPx(sc.X, sc.Y);
                var mods = Mods(Keys.ParseModifiers(sc.Modifiers));
                Move(s, pid, p, mods);
                _apps.Scroll(pid, p, sc.Dy, sc.Dx, mods);
                break;
            }
            case TypeGesture ty:
                if (ty.FocusX is { } fx) await Do(s, pid, new ClickGesture { X = fx, Y = ty.FocusY!.Value }, ct).ConfigureAwait(false);
                if (ty.AsKeys)
                {
                    foreach (var ch in ty.Text)
                    {
                        if (!Keys.TryVirtualKey(ch.ToString(), out var vk)) { _apps.Text(pid, ch.ToString()); continue; }
                        var shift = char.IsUpper(ch) ? AppMods.Shift : AppMods.None;
                        _apps.Key(pid, vk, true, shift);
                        _apps.Key(pid, vk, false, shift);
                    }
                }
                else _apps.Text(pid, ty.Text.Replace("\r\n", "\n"));
                s.Keyboard = pid;
                break;
            case KeysGesture k:
            {
                if (k.FocusX is { } kx) await Do(s, pid, new ClickGesture { X = kx, Y = k.FocusY!.Value }, ct).ConfigureAwait(false);
                var combo = Keys.Parse(k.Combo);
                var mods = Mods(combo.Modifiers);
                for (var i = 0; i < k.Repeat; i++)
                {
                    _apps.Key(pid, combo.Key, true, mods);
                    _apps.Key(pid, combo.Key, false, mods);
                }
                s.Keyboard = pid;
                break;
            }
            default:
                throw new NotDirectException($"{g.Describe} cannot be sent to an app directly.");
        }
    }

    private void Move(HandState s, AppTarget pid, PointPx p, AppMods mods)
    {
        _apps.Mouse(pid, s.Held is not null ? AppMouse.Drag : AppMouse.Move, p, s.Held ?? MouseButton.Left, 0, mods);
        s.Position = p;
    }

    private static AppMods Mods(IEnumerable<ushort> vks)
    {
        var m = AppMods.None;
        foreach (var vk in vks)
            m |= vk switch { Keys.Shift => AppMods.Shift, Keys.Control => AppMods.Control, Keys.Alt => AppMods.Alt, Keys.Win => AppMods.Command, _ => AppMods.None };
        return m;
    }
}
