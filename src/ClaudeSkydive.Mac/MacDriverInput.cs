using System.Diagnostics;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// A real HID mouse per cursor, through the DriverKit driver (driver/mac): what the Windows driver
/// does, on a Mac. macOS still merges every mouse into one pointer, so cursors take turns on it (the
/// arbiter), but each agent's input is its own device: macOS and apps see real mice, the person's
/// own mouse is told apart by vendor id, and input passes where synthetic events are refused.
/// Keys and text still go as CoreGraphics events (the driver makes mice only, as on Windows).
/// </summary>
internal sealed class MacDriverInput : IInputBackend, IDisposable
{
    public const int Vendor = 0xF00D;
    private const int AbsMax = 32767;

    private readonly Dictionary<int, Buttons> _held = new();
    private readonly MacRealInput _keys;
    private readonly int _count;
    private bool _mainDisplayOnly;

    private MacDriverInput(int count)
    {
        _count = count;
        _keys = new MacRealInput(count);
    }

    public static MacDriverInput? TryOpen(int cursors, out string why)
    {
        var info = Sd.DriverOpen(cursors, out why);
        if (info is null) return null;
        if (info.Value.Vendor != Vendor) { why = $"unexpected driver (vendor 0x{info.Value.Vendor:X4})"; Sd.sd_drv_close(); return null; }
        var d = new MacDriverInput((int)info.Value.Count);
        d.Calibrate();
        why = $"{info.Value.Count} virtual mice (driver v{info.Value.Version}), absolute across {(d._mainDisplayOnly ? "the main display" : "the whole desktop")}";
        return d;
    }

    public string Name => "driver";
    public bool DevicePerCursor => true;
    public int MaxCursors => _count;
    public RectPx VirtualScreen => MacPlatform.Desktop();

    /// <summary>Absolute pointers map to the whole desktop or to the main display depending on macOS: find out which.</summary>
    private void Calibrate()
    {
        var desk = MacPlatform.Desktop();
        var main = Sd.Displays().FirstOrDefault();
        var probe = new PointPx(main.X + main.Width / 3, main.Y + main.Height / 3);
        foreach (var mainOnly in new[] { false, true })
        {
            _mainDisplayOnly = mainOnly;
            Submit(0, probe, Buttons.None);
            if (WaitFor(probe, 6, 150)) return;
        }
        _mainDisplayOnly = desk == main; // could not tell (no pointer movement yet): the safer guess
    }

    private (ushort X, ushort Y) ToAbsolute(PointPx p)
    {
        var area = _mainDisplayOnly ? Sd.Displays().FirstOrDefault() : MacPlatform.Desktop();
        static ushort Scale(int v, int origin, int size) =>
            (ushort)Math.Clamp((int)Math.Round((v - origin + 0.5) * (AbsMax + 1) / Math.Max(1, size)), 0, AbsMax);
        return (Scale(p.X, area.X, area.Width), Scale(p.Y, area.Y, area.Height));
    }

    private void Submit(int index, PointPx at, Buttons buttons, int wheel = 0, int hwheel = 0)
    {
        var (x, y) = ToAbsolute(at);
        if (Sd.sd_drv_report((uint)index, x, y, (byte)buttons, (sbyte)Math.Clamp(wheel, -127, 127), (sbyte)Math.Clamp(hwheel, -127, 127)) != 0)
            throw new InvalidOperationException($"The driver refused a report: {Sd.LastError}.");
    }

    /// <summary>Reports travel through the HID stack asynchronously: wait for the pointer to arrive.</summary>
    private static bool WaitFor(PointPx target, int tolerance, int timeoutMs = 100)
    {
        var sw = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Sd.sd_cursor(out var cx, out var cy);
            if (new PointPx((int)Math.Round(cx), (int)Math.Round(cy)).DistanceTo(target) <= tolerance) return true;
            if (sw.ElapsedTicks < Stopwatch.Frequency / 1000) spin.SpinOnce(sleep1Threshold: -1);
            else Thread.Sleep(1);
        }
        return false;
    }

    public void MovePointer(int cursor, PointPx to)
    {
        _held.TryGetValue(cursor, out var held);
        Submit(cursor - 1, to, held);
        // Rounding across 0..32767 can land a point off: the move came from this cursor's mouse, this fixes the last point.
        if (WaitFor(to, 2)) Sd.sd_warp(to.X, to.Y);
    }

    public PointPx GetPointer()
    {
        Sd.sd_cursor(out var x, out var y);
        return new PointPx((int)Math.Round(x), (int)Math.Round(y));
    }

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        // A real device: macOS counts double clicks from timing and distance, as for a person's mouse.
        Submit(cursor - 1, at, buttons);
        _held[cursor] = buttons;
    }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal)
    {
        _held.TryGetValue(cursor, out var held);
        Submit(cursor - 1, at, held, vertical, horizontal);
    }

    public void Key(ushort vk, bool down) => _keys.Key(vk, down);
    public void Text(string text) => _keys.Text(text);

    public void Dispose()
    {
        // Let go of anything still held, then disconnect.
        foreach (var (cursor, held) in _held.ToList())
            if (held != Buttons.None) { try { Submit(cursor - 1, GetPointer(), Buttons.None); } catch { } }
        Sd.sd_drv_close();
    }
}
