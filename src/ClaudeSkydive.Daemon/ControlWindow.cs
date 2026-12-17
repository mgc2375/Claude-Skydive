using ClaudeSkydive.Daemon.Backends;
using static ClaudeSkydive.Daemon.Native.User32;

namespace ClaudeSkydive.Daemon;

/// <summary>
/// A hidden window that (1) notices a person using the real mouse or keyboard, through Raw Input,
/// and makes agents wait, and (2) owns the global hotkeys:
///   Ctrl+Alt+Shift+P  pause / resume every agent
///   Ctrl+Alt+Shift+X  emergency stop: release every held button and pause
/// </summary>
internal sealed class ControlWindow : NativeWindow, IDisposable
{
    private const int HotkeyPause = 1, HotkeyStop = 2;
    private readonly Arbiter _arbiter;
    private readonly Dictionary<IntPtr, bool> _ours = new();

    public ControlWindow(Arbiter arbiter)
    {
        _arbiter = arbiter;
        CreateHandle(new CreateParams { Caption = "claude-skydive control" });

        var devices = new[]
        {
            new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_INPUTSINK, hwndTarget = Handle },
            new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_INPUTSINK, hwndTarget = Handle },
        };
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTDEVICE>()))
            Log.Error("Raw Input registration failed: agents will not pause when a person uses the mouse.");

        const uint mods = MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT;
        if (!RegisterHotKey(Handle, HotkeyPause, mods, 'P')) Log.Error("Could not register Ctrl+Alt+Shift+P (in use by another program).");
        if (!RegisterHotKey(Handle, HotkeyStop, mods, 'X')) Log.Error("Could not register Ctrl+Alt+Shift+X (in use by another program).");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_INPUT) OnRawInput(m.LParam);
        else if (m.Msg == WM_HOTKEY) OnHotkey((int)m.WParam);
        base.WndProc(ref m);
    }

    private void OnRawInput(IntPtr handle)
    {
        uint size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTHEADER>();
        if (GetRawInputData(handle, RID_HEADER, out var header, ref size, size) == unchecked((uint)-1)) return;
        // hDevice is zero for SendInput and SetCursorPos: that is us.
        if (header.hDevice == IntPtr.Zero) return;
        if (header.dwType == RIM_TYPEMOUSE && IsOurDevice(header.hDevice)) return;
        _arbiter.NotifyHumanInput();
    }

    private bool IsOurDevice(IntPtr device)
    {
        if (_ours.TryGetValue(device, out var ours)) return ours;
        uint chars = 0;
        GetRawInputDeviceInfo(device, RIDI_DEVICENAME, null, ref chars);
        var name = "";
        if (chars > 0)
        {
            var buffer = new char[chars];
            if (GetRawInputDeviceInfo(device, RIDI_DEVICENAME, buffer, ref chars) > 0) name = new string(buffer).TrimEnd('\0');
        }
        ours = DriverBackend.IsOurs(name);
        _ours[device] = ours;
        return ours;
    }

    private void OnHotkey(int id)
    {
        if (id == HotkeyPause)
        {
            if (_arbiter.PauseReason is null) { _arbiter.Pause("paused from the keyboard (Ctrl+Alt+Shift+P resumes)"); Log.Info("Paused by hotkey."); }
            else { _arbiter.Resume(); Log.Info("Resumed by hotkey."); }
        }
        else if (id == HotkeyStop)
        {
            _arbiter.EmergencyStop("emergency stop from the keyboard (Ctrl+Alt+Shift+P resumes)");
            Log.Info("Emergency stop by hotkey.");
        }
    }

    public void Dispose()
    {
        UnregisterHotKey(Handle, HotkeyPause);
        UnregisterHotKey(Handle, HotkeyStop);
        DestroyHandle();
    }
}
