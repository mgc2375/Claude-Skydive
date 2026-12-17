using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ClaudeSkydive.Daemon.Native;

namespace ClaudeSkydive.Daemon.Backends;

/// <summary>Mirror of driver/Public.h. Change both together.</summary>
internal static class DriverContract
{
    public static readonly Guid Interface = new("9007f01b-7ff4-4709-94cb-1e23667a039e");
    public const int AbsMax = 32767;
    public const uint IoctlGetInfo = (0x22u << 16) | (1u << 14) | (0x800u << 2);
    public const uint IoctlReport = (0x22u << 16) | (2u << 14) | (0x801u << 2);
    public const ushort VendorId = 0xF00D;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Info { public uint Version; public uint CursorCount; public ushort VendorId; public ushort ProductIdBase; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Report { public uint Cursor; public ushort X; public ushort Y; public byte Buttons; public sbyte Wheel; public sbyte HWheel; public byte Reserved; }
}

/// <summary>
/// Each cursor is its own virtual HID mouse created by the driver. Windows still moves one system
/// pointer, but every event is attributed to the cursor's own device, and a person's real mouse
/// can be told apart from the agents'.
/// </summary>
internal sealed class DriverBackend : IInputBackend, IDisposable
{
    private enum Mapping { VirtualDesktop, PrimaryMonitor }

    private readonly SafeFileHandle _device;
    private readonly Dictionary<int, Buttons> _held = new();
    private readonly Dictionary<int, PointPx> _last = new();
    private Mapping _mapping = Mapping.VirtualDesktop;

    private DriverBackend(SafeFileHandle device, int cursors)
    {
        _device = device;
        MaxCursors = cursors;
    }

    public string Name => "driver";
    public bool DevicePerCursor => true;
    public int MaxCursors { get; }
    public RectPx VirtualScreen => User32.VirtualScreen();

    /// <summary>Opens the driver and works out how Windows maps its absolute coordinates. Null if it is not installed.</summary>
    public static unsafe DriverBackend? TryOpen(out string why)
    {
        var path = SetupApi.InterfacePaths(DriverContract.Interface).FirstOrDefault();
        if (path is null) { why = "the claude-skydive driver is not installed (see README: Install the driver)."; return null; }
        var handle = Kernel32.CreateFile(path, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE,
            Kernel32.FILE_SHARE_READ | Kernel32.FILE_SHARE_WRITE, IntPtr.Zero, Kernel32.OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid) { why = $"could not open the driver (error {Marshal.GetLastPInvokeError()})."; return null; }

        DriverContract.Info info;
        if (!Kernel32.DeviceIoControl(handle, DriverContract.IoctlGetInfo, null, 0, &info, sizeof(DriverContract.Info), out _, IntPtr.Zero))
        {
            why = $"the driver did not answer (error {Marshal.GetLastPInvokeError()}).";
            handle.Dispose();
            return null;
        }
        if (info.CursorCount == 0) { why = "the driver created no virtual mice."; handle.Dispose(); return null; }

        var backend = new DriverBackend(handle, (int)info.CursorCount);
        if (!backend.Calibrate(out why)) { backend.Dispose(); return null; }
        why = $"{info.CursorCount} virtual mice, coordinates mapped to the {backend._mapping}.";
        return backend;
    }

    /// <summary>Windows maps absolute HID pointers to the whole desktop or the primary monitor depending on the stack; test which.</summary>
    private bool Calibrate(out string why)
    {
        var original = User32.CursorPos();
        var primary = new PointPx(User32.GetSystemMetrics(User32.SM_CXSCREEN) / 3, User32.GetSystemMetrics(User32.SM_CYSCREEN) / 3);
        try
        {
            foreach (var m in new[] { Mapping.VirtualDesktop, Mapping.PrimaryMonitor })
            {
                _mapping = m;
                Submit(0, primary, Buttons.None);
                if (WaitFor(primary, 3)) { why = ""; return true; }
            }
            why = $"the pointer did not go where the driver sent it (asked for {primary}, got {User32.CursorPos()}).";
            return false;
        }
        finally
        {
            User32.SetCursorPos(original.X, original.Y);
        }
    }

    private (ushort X, ushort Y) ToAbsolute(PointPx p)
    {
        RectPx area = _mapping == Mapping.VirtualDesktop
            ? User32.VirtualScreen()
            : new RectPx(0, 0, User32.GetSystemMetrics(User32.SM_CXSCREEN), User32.GetSystemMetrics(User32.SM_CYSCREEN));
        static ushort Scale(int v, int origin, int size) =>
            (ushort)Math.Clamp((int)Math.Round((v - origin + 0.5) * (DriverContract.AbsMax + 1) / Math.Max(1, size)), 0, DriverContract.AbsMax);
        return (Scale(p.X, area.X, area.Width), Scale(p.Y, area.Y, area.Height));
    }

    private unsafe void Submit(int cursorIndex, PointPx at, Buttons buttons, int wheel = 0, int hwheel = 0)
    {
        var (x, y) = ToAbsolute(at);
        var report = new DriverContract.Report
        {
            Cursor = (uint)cursorIndex, X = x, Y = y, Buttons = (byte)buttons,
            Wheel = (sbyte)Math.Clamp(wheel, -127, 127), HWheel = (sbyte)Math.Clamp(hwheel, -127, 127),
        };
        if (!Kernel32.DeviceIoControl(_device, DriverContract.IoctlReport, &report, sizeof(DriverContract.Report), null, 0, out _, IntPtr.Zero))
            throw new InvalidOperationException($"The driver refused a report (error {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>
    /// Reports travel through the HID stack asynchronously: wait until the pointer arrives. Spins
    /// briefly first (arrival usually takes well under a millisecond), then yields in 1 ms steps.
    /// </summary>
    private static bool WaitFor(PointPx target, int tolerance, int timeoutMs = 100)
    {
        var sw = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (User32.CursorPos().DistanceTo(target) <= tolerance) return true;
            if (sw.ElapsedTicks < Stopwatch.Frequency / 1000) spin.SpinOnce(sleep1Threshold: -1);
            else Thread.Sleep(1);
        }
        return false;
    }

    public void MovePointer(int cursor, PointPx to)
    {
        _held.TryGetValue(cursor, out var held);
        Submit(cursor - 1, to, held);
        _last[cursor] = to;
        // Wait for arrival within rounding distance, then make it exact. Rounding across 0..32767 can
        // land a pixel off; the event already came from this cursor's device, this only fixes the last pixel.
        if (WaitFor(to, 3) && User32.CursorPos() != to) User32.SetCursorPos(to.X, to.Y);
    }

    public PointPx GetPointer() => User32.CursorPos();

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        Submit(cursor - 1, at, buttons);
        _held[cursor] = buttons;
        // Let the HID stack deliver the button change before anything else happens.
        Thread.Sleep(1);
    }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal)
    {
        _held.TryGetValue(cursor, out var held);
        var steps = Math.Max(Math.Abs(vertical), Math.Abs(horizontal));
        for (var i = 0; i < steps; i++)
        {
            Submit(cursor - 1, at, held, i < Math.Abs(vertical) ? Math.Sign(vertical) : 0, i < Math.Abs(horizontal) ? Math.Sign(horizontal) : 0);
            Thread.Sleep(2);
        }
    }

    // The driver has no keyboard: the keyboard is shared anyway, so it goes through SendInput.
    public void Key(ushort vk, bool down) => User32.Send(User32.Key(vk, down));
    public void Text(string text) => SendInputBackend.SendText(text);

    /// <summary>Does this Raw Input device name belong to one of our virtual mice?</summary>
    public static bool IsOurs(string deviceName) =>
        deviceName.Contains($"VID_{DriverContract.VendorId:X4}", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => _device.Dispose();
}
