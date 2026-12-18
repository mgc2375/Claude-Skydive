using ClaudeSkydive.Direct;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>Windows virtual-key codes (what the core speaks) to macOS key codes (kVK_*).</summary>
internal static class MacKeys
{
    private static readonly Dictionary<ushort, int> Map = new()
    {
        ['A'] = 0, ['S'] = 1, ['D'] = 2, ['F'] = 3, ['H'] = 4, ['G'] = 5, ['Z'] = 6, ['X'] = 7, ['C'] = 8, ['V'] = 9,
        ['B'] = 11, ['Q'] = 12, ['W'] = 13, ['E'] = 14, ['R'] = 15, ['Y'] = 16, ['T'] = 17, ['1'] = 18, ['2'] = 19,
        ['3'] = 20, ['4'] = 21, ['6'] = 22, ['5'] = 23, [0xBB] = 24, ['9'] = 25, ['7'] = 26, [0xBD] = 27, ['8'] = 28,
        ['0'] = 29, [0xDD] = 30, ['O'] = 31, ['U'] = 32, [0xDB] = 33, ['I'] = 34, ['P'] = 35, [0x0D] = 36, ['L'] = 37,
        ['J'] = 38, [0xDE] = 39, ['K'] = 40, [0xBA] = 41, [0xDC] = 42, [0xBC] = 43, [0xBF] = 44, ['N'] = 45, ['M'] = 46,
        [0xBE] = 47, [0x09] = 48, [0x20] = 49, [0xC0] = 50, [0x08] = 51, [0x1B] = 53,
        [Keys.Win] = 55, [Keys.Shift] = 56, [0x14] = 57, [Keys.Alt] = 58, [Keys.Control] = 59,
        [0x70] = 122, [0x71] = 120, [0x72] = 99, [0x73] = 118, [0x74] = 96, [0x75] = 97, [0x76] = 98, [0x77] = 100,
        [0x78] = 101, [0x79] = 109, [0x7A] = 103, [0x7B] = 111, [0x7C] = 105, [0x7D] = 107, [0x7E] = 113, [0x7F] = 106,
        [0x2D] = 114, [0x24] = 115, [0x21] = 116, [0x2E] = 117, [0x23] = 119, [0x22] = 121,
        [0x25] = 123, [0x27] = 124, [0x28] = 125, [0x26] = 126,
    };

    public static int Code(ushort vk) =>
        Map.TryGetValue(vk, out var code) ? code : throw new GestureException(ErrorCodes.BadRequest, $"key 0x{vk:X2} has no Mac equivalent.");

    public static int Mods(AppMods m) => (int)m; // same bits: 1 shift, 2 control, 4 option, 8 command

    public static int Button(MouseButton b) => b switch
    {
        MouseButton.Left => 0, MouseButton.Right => 1, MouseButton.Middle => 2, MouseButton.X1 => 3, _ => 4,
    };
}

/// <summary>
/// The real system cursor and keyboard through CoreGraphics (the HID event tap): one pointer that the
/// arbiter shares between cursors in turns. Double clicks carry the click count macOS needs.
/// </summary>
internal sealed class MacRealInput : IInputBackend, IPixelWheel
{
    private readonly Dictionary<int, Buttons> _buttons = new();
    private int _mods;
    private (MouseButton Button, PointPx At, DateTime When, int Count) _lastClick;

    public MacRealInput(int maxCursors) => MaxCursors = maxCursors;

    public string Name => "coregraphics";
    public bool DevicePerCursor => false;
    public int MaxCursors { get; }

    public RectPx VirtualScreen
    {
        get
        {
            var d = Sd.Displays();
            if (d.Count == 0) return new RectPx(0, 0, 1440, 900);
            int x0 = d.Min(r => r.X), y0 = d.Min(r => r.Y), x1 = d.Max(r => r.Right), y1 = d.Max(r => r.Bottom);
            return new RectPx(x0, y0, x1 - x0, y1 - y0);
        }
    }

    private Buttons Held => _buttons.Values.Aggregate(Buttons.None, (a, b) => a | b);

    public void MovePointer(int cursor, PointPx to)
    {
        var held = Held;
        var button = held.HasFlag(Buttons.Left) ? 0 : held.HasFlag(Buttons.Right) ? 1 : held != Buttons.None ? 2 : -1;
        Sd.sd_mouse(0, 0, button < 0 ? 0 : 3, to.X, to.Y, Math.Max(0, button), 0, _mods, Sd.Marker);
        // macOS moves the pointer a moment after the event is posted (under 1 ms as a rule, 14 ms seen), so a
        // position read straight away is the old one and the press is called off. Wait for it to land; if it
        // never does, the caller's own check still refuses to press.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (GetPointer().DistanceTo(to) > 1 && clock.ElapsedMilliseconds < ArrivalMs)
            if (clock.ElapsedMilliseconds < 2) Thread.SpinWait(200); else Thread.Sleep(1);
    }

    private const int ArrivalMs = 60;

    public PointPx GetPointer()
    {
        Sd.sd_cursor(out var x, out var y);
        return new PointPx((int)Math.Round(x), (int)Math.Round(y));
    }

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        _buttons.TryGetValue(cursor, out var before);
        foreach (var (flag, button) in new[] { (Buttons.Left, MouseButton.Left), (Buttons.Right, MouseButton.Right), (Buttons.Middle, MouseButton.Middle), (Buttons.X1, MouseButton.X1), (Buttons.X2, MouseButton.X2) })
        {
            var was = before.HasFlag(flag);
            var now = buttons.HasFlag(flag);
            if (was == now) continue;
            if (now)
            {
                // macOS counts multi-clicks from the event's click state, not from timing.
                var c = _lastClick;
                var count = c.Button == button && at.DistanceTo(c.At) <= 4 && DateTime.UtcNow - c.When < TimeSpan.FromMilliseconds(500) ? c.Count + 1 : 1;
                _lastClick = (button, at, DateTime.UtcNow, count);
                Sd.sd_mouse(0, 0, 1, at.X, at.Y, MacKeys.Button(button), count, _mods, Sd.Marker);
            }
            else Sd.sd_mouse(0, 0, 2, at.X, at.Y, MacKeys.Button(button), _lastClick.Count, _mods, Sd.Marker);
        }
        _buttons[cursor] = buttons;
    }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal) =>
        Sd.sd_scroll(0, 0, at.X, at.Y, vertical, horizontal, _mods, Sd.Marker);

    public bool ScrollsAtPoint => true;
    public void WheelPixels(int cursor, PointPx at, int vertical, int horizontal) =>
        Sd.sd_scroll_px(at.X, at.Y, vertical, horizontal, _mods, Sd.Marker);

    public void Key(ushort vk, bool down)
    {
        var bit = vk switch { Keys.Shift => 1, Keys.Control => 2, Keys.Alt => 4, Keys.Win => 8, _ => 0 };
        if (bit != 0) _mods = down ? _mods | bit : _mods & ~bit;
        Sd.sd_key(0, MacKeys.Code(vk), down ? 1 : 0, _mods, Sd.Marker);
    }

    public void Text(string text) => Sd.sd_text(0, text, Sd.Marker);
}

/// <summary>Events straight into an app's own queue (CGEventPostToPid): no shared cursor, apps in parallel.</summary>
internal sealed class MacAppEvents : IAppEvents
{
    public AppTarget? At(PointPx p)
    {
        var (pid, window, app) = Sd.PidAt(p.X, p.Y);
        return pid <= 0 ? null : new AppTarget(pid, app, window);
    }

    public string? Refuses(AppTarget app) =>
        Sd.sd_secure_input() != 0 ? "a password field has secure input on, so typed events are blocked" : null;

    public void Mouse(AppTarget app, AppMouse kind, PointPx p, MouseButton button, int clickCount, AppMods mods) =>
        Sd.sd_mouse(app.Pid, app.Window, (int)kind, p.X, p.Y, MacKeys.Button(button), clickCount, MacKeys.Mods(mods), Sd.Marker);

    public void Scroll(AppTarget app, PointPx p, int dy, int dx, AppMods mods) =>
        Sd.sd_scroll(app.Pid, app.Window, p.X, p.Y, dy, dx, MacKeys.Mods(mods), Sd.Marker);

    public void Key(AppTarget app, ushort vk, bool down, AppMods mods) =>
        Sd.sd_key(app.Pid, MacKeys.Code(vk), down ? 1 : 0, MacKeys.Mods(mods), Sd.Marker);

    public void Text(AppTarget app, string text) => Sd.sd_text(app.Pid, text, Sd.Marker);
}
