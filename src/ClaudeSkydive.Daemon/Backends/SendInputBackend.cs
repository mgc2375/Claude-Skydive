using static ClaudeSkydive.Daemon.Native.User32;

namespace ClaudeSkydive.Daemon.Backends;

/// <summary>
/// No driver: every cursor shares Windows' one pointer, positioned exactly with SetCursorPos and
/// clicked with SendInput. The arbiter still keeps gestures atomic; only per-cursor device identity is lost.
/// </summary>
internal sealed class SendInputBackend : IInputBackend, IPixelWheel
{
    private readonly Dictionary<int, Buttons> _held = new();

    public SendInputBackend(int maxCursors) => MaxCursors = maxCursors;

    public string Name => "sendinput";
    public bool DevicePerCursor => false;
    public int MaxCursors { get; }
    public RectPx VirtualScreen => Native.User32.VirtualScreen();

    public void MovePointer(int cursor, PointPx to)
    {
        if (!SetCursorPos(to.X, to.Y)) throw new InvalidOperationException($"SetCursorPos({to}) failed.");
    }

    public PointPx GetPointer() => CursorPos();

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        _held.TryGetValue(cursor, out var before);
        var events = ButtonEvents(before, buttons);
        if (events.Count == 0) return;
        Send(events.ToArray());
        _held[cursor] = buttons;
    }

    internal static List<INPUT> ButtonEvents(Buttons before, Buttons after)
    {
        var list = new List<INPUT>();
        void Edge(Buttons b, uint down, uint up, uint data = 0)
        {
            if (!before.HasFlag(b) && after.HasFlag(b)) list.Add(Mouse(down, data));
            if (before.HasFlag(b) && !after.HasFlag(b)) list.Add(Mouse(up, data));
        }
        Edge(Buttons.Left, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
        Edge(Buttons.Right, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP);
        Edge(Buttons.Middle, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP);
        Edge(Buttons.X1, MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, 1);
        Edge(Buttons.X2, MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, 2);
        return list;
    }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal)
    {
        var list = new List<INPUT>();
        if (vertical != 0) list.Add(Mouse(MOUSEEVENTF_WHEEL, unchecked((uint)(vertical * WHEEL_DELTA))));
        if (horizontal != 0) list.Add(Mouse(MOUSEEVENTF_HWHEEL, unchecked((uint)(horizontal * WHEEL_DELTA))));
        Send(list.ToArray());
    }

    // Windows scrolls what is under the pointer, in 120ths of a notch; a notch is about 100 pixels.
    public bool ScrollsAtPoint => false;
    public void WheelPixels(int cursor, PointPx at, int vertical, int horizontal)
    {
        var list = new List<INPUT>();
        if (vertical != 0) list.Add(Mouse(MOUSEEVENTF_WHEEL, unchecked((uint)(vertical * WHEEL_DELTA / 100))));
        if (horizontal != 0) list.Add(Mouse(MOUSEEVENTF_HWHEEL, unchecked((uint)(-horizontal * WHEEL_DELTA / 100))));
        Send(list.ToArray());
    }

    public void Key(ushort vk, bool down) => Send(Native.User32.Key(vk, down));

    public void Text(string text) => SendText(text);

    /// <summary>Unicode characters as key events; line breaks as Enter so they work in single-line fields too.</summary>
    internal static void SendText(string text)
    {
        var list = new List<INPUT>();
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { list.Add(Native.User32.Key(0x0D, true)); list.Add(Native.User32.Key(0x0D, false)); continue; }
            if (ch == '\t') { list.Add(Native.User32.Key(0x09, true)); list.Add(Native.User32.Key(0x09, false)); continue; }
            list.Add(Unicode(ch, true));
            list.Add(Unicode(ch, false));
        }
        // Windows caps how much one SendInput call takes; send in chunks.
        foreach (var chunk in list.Chunk(200)) Send(chunk);
    }
}
