namespace ClaudeSkydive.Direct;

/// <summary>Where a point lands: the deepest window there, its UI thread, and the point in its client area.</summary>
public sealed record WindowTarget(IntPtr Hwnd, uint ThreadId, PointPx Client, bool ClientArea, bool WantsDoubleClicks);

/// <summary>
/// The window system as direct input needs it. Windows implementation: WindowFromPoint and child
/// hit-testing, a WH_GETMESSAGE hook that loads mchook.dll into the target thread, PostMessage.
/// </summary>
public interface IWindowSystem
{
    /// <summary>The window under a screen point, or null if there is none.</summary>
    WindowTarget? At(PointPx screen);
    /// <summary>The same window, with a screen point converted to its client coordinates.</summary>
    PointPx ToClient(IntPtr hwnd, PointPx screen);
    /// <summary>Load the context hook into the window's thread. False when it cannot be (elevated, 32-bit, gone).</summary>
    bool Prepare(WindowTarget target, out string? why);
    bool Post(IntPtr hwnd, uint message, nuint wParam, nint lParam);
    /// <summary>The registered "ClaudeSkydive.Context.v1" message id.</summary>
    uint ContextMessage { get; }
}

/// <summary>A gesture direct input cannot do (non-client area, unhookable app); the caller may use real input.</summary>
public sealed class NotDirectException : Exception
{
    public NotDirectException(string message) : base(message) { }
}

public static class Wm
{
    public const uint MouseMove = 0x0200, LButtonDown = 0x0201, LButtonUp = 0x0202, LButtonDblClk = 0x0203;
    public const uint RButtonDown = 0x0204, RButtonUp = 0x0205, RButtonDblClk = 0x0206;
    public const uint MButtonDown = 0x0207, MButtonUp = 0x0208, MButtonDblClk = 0x0209;
    public const uint MouseWheel = 0x020A, XButtonDown = 0x020B, XButtonUp = 0x020C, XButtonDblClk = 0x020D, MouseHWheel = 0x020E;
    public const uint KeyDown = 0x0100, KeyUp = 0x0101, Char = 0x0102, SysKeyDown = 0x0104, SysKeyUp = 0x0105;
    public const nuint MkLButton = 0x1, MkRButton = 0x2, MkShift = 0x4, MkControl = 0x8, MkMButton = 0x10, MkXButton1 = 0x20, MkXButton2 = 0x40;
}

/// <summary>
/// Input that never goes through Windows' single cursor. Each hand posts its own mouse and keyboard
/// messages straight to the window it is aiming at, each preceded by a context message that tells
/// mchook.dll (inside the app) which hand it is, where it is, and what it is holding. Hands never
/// wait for each other: the only ordering is that one hand's context and message stay adjacent in a
/// thread's queue, which takes microseconds.
/// </summary>
public sealed class DirectInput : IDirectRoute
{
    public const uint ConcurrentFlag = 1u << 24, ForgetFlag = 1u << 25;

    private readonly IWindowSystem _ws;
    private readonly Dictionary<uint, object> _threadLocks = new();
    private readonly Dictionary<int, HandState> _hands = new();
    private readonly object _gate = new();

    public DirectInput(IWindowSystem ws) => _ws = ws;

    /// <summary>Turns text / image targets into points as each gesture runs (set by the arbiter).</summary>
    public Func<Gesture, CancellationToken, Task<Gesture>>? Resolve { get; set; }

    public int DragStepPx { get; init; } = 24;
    public int DragStepMs { get; init; } = 2;

    private sealed class HandState
    {
        public PointPx Position;
        public Buttons Buttons;
        public byte Modifiers;
        public IntPtr KeyboardTarget;
        public uint KeyboardThread;
        /// <summary>The window a held button went down on: all moves and the release go there.</summary>
        public WindowTarget? DownOn;
    }

    private HandState State(int hand)
    {
        lock (_gate)
        {
            if (!_hands.TryGetValue(hand, out var s)) _hands[hand] = s = new HandState();
            return s;
        }
    }

    /// <summary>Can this gesture go direct? (Everything that is input; waits and moves are handled anyway.)</summary>
    bool IDirectRoute.Handles(Gesture g) => Handles(g);

    public static bool Handles(Gesture g) => g is ClickGesture or PressGesture or ReleaseGesture or DragGesture or ScrollGesture
        or HoverGesture or TypeGesture or KeysGesture or MoveGesture or WaitGesture or SequenceGesture;

    public async Task RunAsync(int hand, Gesture g, bool concurrent, CancellationToken ct)
    {
        if (hand is < 1 or > 63) throw new GestureException(ErrorCodes.BadRequest, "direct input supports hands 1-63.");
        var s = State(hand);
        var flags = concurrent ? ConcurrentFlag : 0;
        if (g is not SequenceGesture && Sight.Targets.Has(g))
        {
            if (Resolve is null) throw new GestureException(ErrorCodes.Failed, "this PC has no local sight, so text and image targets are not available.");
            g = await Resolve(g, ct).ConfigureAwait(false);
        }
        switch (g)
        {
            case MoveGesture m:
                s.Position = new PointPx(m.X, m.Y);
                break;
            case WaitGesture w:
                await Task.Delay(w.Ms, ct).ConfigureAwait(false);
                break;
            case SequenceGesture seq:
                foreach (var step in seq.Steps) await RunAsync(hand, step, concurrent, ct).ConfigureAwait(false);
                break;
            case HoverGesture h:
                MouseTo(hand, s, new PointPx(h.X, h.Y), flags);
                await Task.Delay(h.DwellMs, ct).ConfigureAwait(false);
                break;
            case ClickGesture c:
                WithModifiers(s, c.Modifiers, () =>
                {
                    var p = new PointPx(c.X, c.Y);
                    var t = MouseTo(hand, s, p, flags);
                    for (var i = 0; i < c.Count; i++)
                    {
                        // The second click of a double click is a DBLCLK message for windows that ask for them.
                        var dbl = i == 1 && t.WantsDoubleClicks;
                        Button(hand, s, t, p, c.Button, down: true, dbl, flags);
                        Button(hand, s, t, p, c.Button, down: false, false, flags);
                    }
                    s.KeyboardTarget = t.Hwnd;
                    s.KeyboardThread = t.ThreadId;
                });
                break;
            case PressGesture pr:
            {
                var p = new PointPx(pr.X, pr.Y);
                var t = MouseTo(hand, s, p, flags);
                Button(hand, s, t, p, pr.Button, down: true, false, flags);
                s.DownOn = t;
                s.KeyboardTarget = t.Hwnd;
                s.KeyboardThread = t.ThreadId;
                break;
            }
            case ReleaseGesture r:
            {
                var p = r.X is { } rx ? new PointPx(rx, r.Y!.Value) : s.Position;
                var t = s.DownOn ?? Target(p);
                if (r.X is not null) MoveWithin(hand, s, t, p, flags);
                Button(hand, s, t, p, r.Button, down: false, false, flags);
                if (s.Buttons == Buttons.None) s.DownOn = null;
                break;
            }
            case DragGesture d:
                await Drag(hand, s, d, flags, ct).ConfigureAwait(false);
                break;
            case ScrollGesture sc:
                WithModifiers(s, sc.Modifiers, () =>
                {
                    var p = new PointPx(sc.X, sc.Y);
                    var t = MouseTo(hand, s, p, flags);
                    var screen = (nint)(((long)(ushort)p.Y << 16) | (ushort)p.X); // wheel messages carry screen coordinates
                    if (sc.Dy != 0) Post(hand, s, t, Wm.MouseWheel, (nuint)(((long)(short)(sc.Dy * 120) << 16) & 0xFFFF0000) | MouseKeys(s), screen, flags);
                    if (sc.Dx != 0) Post(hand, s, t, Wm.MouseHWheel, (nuint)(((long)(short)(sc.Dx * 120) << 16) & 0xFFFF0000) | MouseKeys(s), screen, flags);
                });
                break;
            case TypeGesture ty:
                if (ty.FocusX is { } fx) await RunAsync(hand, new ClickGesture { X = fx, Y = ty.FocusY!.Value }, concurrent, ct).ConfigureAwait(false);
                TypeText(hand, s, ty.Text, ty.AsKeys, flags);
                break;
            case KeysGesture k:
                if (k.FocusX is { } kx) await RunAsync(hand, new ClickGesture { X = kx, Y = k.FocusY!.Value }, concurrent, ct).ConfigureAwait(false);
                var combo = Keys.Parse(k.Combo);
                for (var i = 0; i < k.Repeat; i++) PressCombo(hand, s, combo, flags);
                break;
            default:
                throw new NotDirectException($"{g.Describe} cannot be sent directly.");
        }
    }

    /// <summary>Tell the app this hand is gone (its capture and buttons are dropped).</summary>
    public void Forget(int hand)
    {
        HandState? s;
        lock (_gate) _hands.Remove(hand, out s);
        if (s?.KeyboardTarget is { } k && k != IntPtr.Zero)
            lock (LockFor(s.KeyboardThread)) _ws.Post(k, _ws.ContextMessage, (nuint)(hand | (int)ForgetFlag), 0);
    }

    // ------------------------------------------------------------------ mouse

    private WindowTarget Target(PointPx p)
    {
        var t = _ws.At(p) ?? throw new NotDirectException($"no window at {p}.");
        if (!t.ClientArea) throw new NotDirectException($"{p} is on a window frame or title bar; direct input only clicks inside windows.");
        if (!_ws.Prepare(t, out var why)) throw new NotDirectException(why ?? "the app cannot take direct input.");
        return t;
    }

    /// <summary>Hover to a point: a move message at the window there (or the window holding this hand's button).</summary>
    private WindowTarget MouseTo(int hand, HandState s, PointPx p, uint flags)
    {
        var t = s.DownOn ?? Target(p);
        MoveWithin(hand, s, t, p, flags);
        return t;
    }

    private void MoveWithin(int hand, HandState s, WindowTarget t, PointPx p, uint flags)
    {
        s.Position = p;
        var c = _ws.ToClient(t.Hwnd, p);
        Post(hand, s, t, Wm.MouseMove, MouseKeys(s), Client(c), flags);
    }

    private void Button(int hand, HandState s, WindowTarget t, PointPx p, MouseButton b, bool down, bool doubleClick, uint flags)
    {
        var flag = b.ToFlag();
        s.Buttons = down ? s.Buttons | flag : s.Buttons & ~flag;
        var (msgDown, msgUp, msgDbl) = b switch
        {
            MouseButton.Left => (Wm.LButtonDown, Wm.LButtonUp, Wm.LButtonDblClk),
            MouseButton.Right => (Wm.RButtonDown, Wm.RButtonUp, Wm.RButtonDblClk),
            MouseButton.Middle => (Wm.MButtonDown, Wm.MButtonUp, Wm.MButtonDblClk),
            _ => (Wm.XButtonDown, Wm.XButtonUp, Wm.XButtonDblClk),
        };
        var msg = down ? (doubleClick ? msgDbl : msgDown) : msgUp;
        var wParam = MouseKeys(s);
        if (b is MouseButton.X1 or MouseButton.X2) wParam |= (nuint)((b == MouseButton.X1 ? 1 : 2) << 16);
        var c = _ws.ToClient(t.Hwnd, p);
        Post(hand, s, t, msg, wParam, Client(c), flags);
    }

    private async Task Drag(int hand, HandState s, DragGesture d, uint flags, CancellationToken ct)
    {
        var points = d.Path.Select(p => new PointPx(p[0], p[1])).ToList();
        var mods = Keys.ParseModifiers(d.Modifiers);
        var saved = s.Modifiers;
        s.Modifiers = ModifierBits(mods);
        try
        {
            var t = MouseTo(hand, s, points[0], flags);
            Button(hand, s, t, points[0], d.Button, down: true, false, flags);
            s.DownOn = t;
            try
            {
                for (var i = 1; i < points.Count; i++)
                {
                    var from = points[i - 1];
                    var to = points[i];
                    var steps = Math.Clamp(from.DistanceTo(to) / Math.Max(1, DragStepPx), 1, 64);
                    for (var k = 1; k <= steps; k++)
                    {
                        var p = new PointPx(from.X + (to.X - from.X) * k / steps, from.Y + (to.Y - from.Y) * k / steps);
                        MoveWithin(hand, s, t, p, flags);
                        if (DragStepMs > 0) await Task.Delay(DragStepMs, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                Button(hand, s, t, points[^1], d.Button, down: false, false, flags);
                s.DownOn = null;
            }
        }
        finally { s.Modifiers = saved; }
    }

    // ------------------------------------------------------------------ keyboard

    private void TypeText(int hand, HandState s, string text, bool asKeys, uint flags)
    {
        var t = KeyboardTarget(s);
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { Key(hand, s, t, 0x0D, ch: '\r', flags); continue; }
            if (ch == '\t') { Key(hand, s, t, 0x09, ch: '\t', flags); continue; }
            if (asKeys && Keys.TryVirtualKey(ch.ToString(), out var vk))
            {
                var shifted = char.IsUpper(ch);
                var saved = s.Modifiers;
                if (shifted) s.Modifiers |= 1;
                Key(hand, s, t, vk, ch, flags);
                s.Modifiers = saved;
                continue;
            }
            // Unicode text: one character message per UTF-16 unit, as Windows' TranslateMessage produces.
            Post(hand, s, new WindowTarget(t.Hwnd, t.Thread, default, true, false), Wm.Char, ch, 1, flags);
        }
    }

    private void PressCombo(int hand, HandState s, KeyCombo combo, uint flags)
    {
        var t = KeyboardTarget(s);
        var saved = s.Modifiers;
        s.Modifiers = ModifierBits(combo.Modifiers);
        try
        {
            var printable = CharFor(combo.Key, (s.Modifiers & 1) != 0);
            // Ctrl/Alt combinations are commands (accelerators), not text: no character message.
            Key(hand, s, t, combo.Key, (s.Modifiers & 6) == 0 ? printable : null, flags);
        }
        finally { s.Modifiers = saved; }
    }

    private void Key(int hand, HandState s, (IntPtr Hwnd, uint Thread) t, ushort vk, char? ch, uint flags)
    {
        var alt = (s.Modifiers & 4) != 0;
        var lDown = (nint)1 | (alt ? (nint)(1 << 29) : 0);
        var lUp = lDown | unchecked((nint)0xC0000000L);
        var target = new WindowTarget(t.Hwnd, t.Thread, default, true, false);
        Post(hand, s, target, alt ? Wm.SysKeyDown : Wm.KeyDown, vk, lDown, flags);
        if (ch is { } c) Post(hand, s, target, Wm.Char, c, lDown, flags);
        Post(hand, s, target, alt ? Wm.SysKeyUp : Wm.KeyUp, vk, lUp, flags);
    }

    private static char? CharFor(ushort vk, bool shift) => vk switch
    {
        >= 0x41 and <= 0x5A => (char)(shift ? vk : vk + 32),
        >= 0x30 and <= 0x39 => (char)vk,
        0x20 => ' ',
        0x0D => '\r',
        0x09 => '\t',
        0x08 => '\b',
        0x1B => (char)0x1B,
        _ => null,
    };

    private (IntPtr Hwnd, uint Thread) KeyboardTarget(HandState s)
    {
        if (s.KeyboardTarget == IntPtr.Zero)
            throw new NotDirectException("this hand has not clicked anything yet, so it has no field to type into; give focus_x/focus_y.");
        return (s.KeyboardTarget, s.KeyboardThread);
    }

    private void WithModifiers(HandState s, List<string>? names, Action a)
    {
        var saved = s.Modifiers;
        s.Modifiers |= ModifierBits(Keys.ParseModifiers(names));
        try { a(); }
        finally { s.Modifiers = saved; }
    }

    private static byte ModifierBits(IEnumerable<ushort> mods)
    {
        byte b = 0;
        foreach (var m in mods)
            b |= m switch { Keys.Shift => (byte)1, Keys.Control => (byte)2, Keys.Alt => (byte)4, _ => (byte)0 };
        return b;
    }

    // ------------------------------------------------------------------ posting

    private static nuint MouseKeys(HandState s)
    {
        nuint w = 0;
        if (s.Buttons.HasFlag(Buttons.Left)) w |= Wm.MkLButton;
        if (s.Buttons.HasFlag(Buttons.Right)) w |= Wm.MkRButton;
        if (s.Buttons.HasFlag(Buttons.Middle)) w |= Wm.MkMButton;
        if (s.Buttons.HasFlag(Buttons.X1)) w |= Wm.MkXButton1;
        if (s.Buttons.HasFlag(Buttons.X2)) w |= Wm.MkXButton2;
        if ((s.Modifiers & 1) != 0) w |= Wm.MkShift;
        if ((s.Modifiers & 2) != 0) w |= Wm.MkControl;
        return w;
    }

    private static nint Client(PointPx c) => (nint)(((long)(ushort)(short)c.Y << 16) | (ushort)(short)c.X);

    /// <summary>The hand's context, then the message, adjacent in the target thread's queue.</summary>
    private void Post(int hand, HandState s, WindowTarget t, uint message, nuint wParam, nint lParam, uint flags)
    {
        var ctx = (nuint)(uint)(hand | ((int)s.Buttons << 8) | (s.Modifiers << 16)) | flags;
        var pos = (nint)(((long)s.Position.Y << 32) | (uint)s.Position.X);
        lock (LockFor(t.ThreadId))
        {
            if (!_ws.Post(t.Hwnd, _ws.ContextMessage, ctx, pos) || !_ws.Post(t.Hwnd, message, wParam, lParam))
                throw new GestureException(ErrorCodes.Failed, "the window went away (or its queue is full); nothing more was sent.");
        }
    }

    private object LockFor(uint thread)
    {
        lock (_gate)
        {
            if (!_threadLocks.TryGetValue(thread, out var l)) _threadLocks[thread] = l = new object();
            return l;
        }
    }
}
