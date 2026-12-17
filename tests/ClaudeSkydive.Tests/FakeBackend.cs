using System.Collections.Concurrent;

namespace ClaudeSkydive.Tests;

/// <summary>Records every input event instead of sending it.</summary>
internal sealed class FakeBackend : IInputBackend
{
    private PointPx _pointer;
    public ConcurrentQueue<string> Events { get; } = new();
    /// <summary>When set, the pointer lands this far off from where it was sent.</summary>
    public int MissBy { get; set; }
    public int EventDelayMs { get; set; }

    public string Name => "fake";
    public bool DevicePerCursor => true;
    public int MaxCursors { get; set; } = 4;
    public RectPx VirtualScreen => new(0, 0, 1920, 1080);

    public void MovePointer(int cursor, PointPx to)
    {
        _pointer = new PointPx(to.X + MissBy, to.Y);
        Log($"{cursor}:move {to.X},{to.Y}");
    }

    public PointPx GetPointer() => _pointer;

    private readonly Dictionary<int, Buttons> _buttons = new();

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        _buttons.TryGetValue(cursor, out var before);
        foreach (var b in new[] { Buttons.Left, Buttons.Right, Buttons.Middle })
        {
            if (!before.HasFlag(b) && buttons.HasFlag(b)) Log($"{cursor}:down {b}");
            if (before.HasFlag(b) && !buttons.HasFlag(b)) Log($"{cursor}:up {b}");
        }
        _buttons[cursor] = buttons;
    }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal) => Log($"{cursor}:wheel {vertical},{horizontal}");
    public void Key(ushort vk, bool down) => Log($"key {(down ? "down" : "up")} {vk:X2}");
    /// <summary>Called after text is "typed", so a test app can react to it.</summary>
    public Action<string>? OnText { get; set; }
    public void Text(string text) { Log($"text {text}"); OnText?.Invoke(text); }

    private void Log(string e)
    {
        Events.Enqueue(e);
        if (EventDelayMs > 0) Thread.Sleep(EventDelayMs);
    }
}
