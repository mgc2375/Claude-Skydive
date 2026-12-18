namespace ClaudeSkydive;

/// <summary>
/// The only thing that touches real input. Two implementations live in the daemon: one feeds a
/// separate virtual HID mouse per cursor through the driver, the other uses SendInput.
/// Implementations are called from one thread only (the arbiter's).
/// </summary>
public interface IInputBackend
{
    string Name { get; }
    /// <summary>True when each cursor is its own input device (the driver backend).</summary>
    bool DevicePerCursor { get; }
    /// <summary>How many cursors the backend can drive.</summary>
    int MaxCursors { get; }
    RectPx VirtualScreen { get; }

    void MovePointer(int cursor, PointPx to);
    /// <summary>Where the system pointer actually is now.</summary>
    PointPx GetPointer();
    /// <summary>Set the full button state of this cursor's device, at a point.</summary>
    void SetButtons(int cursor, PointPx at, Buttons buttons);
    void Wheel(int cursor, PointPx at, int vertical, int horizontal);
    void Key(ushort vk, bool down);
    void Text(string text);
}

/// <summary>A backend that can scroll by pixels. Others get whole notches.</summary>
public interface IPixelWheel
{
    /// <summary>The system scrolls what is at the given point, wherever the pointer is.</summary>
    bool ScrollsAtPoint { get; }
    void WheelPixels(int cursor, PointPx at, int vertical, int horizontal);
}
