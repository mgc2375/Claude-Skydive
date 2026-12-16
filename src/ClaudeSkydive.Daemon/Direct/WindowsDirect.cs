using System.Runtime.InteropServices;
using ClaudeSkydive.Direct;

namespace ClaudeSkydive.Daemon.Direct;

/// <summary>
/// The real window system for direct input: finds the exact control under a point, loads
/// mchook.dll into that control's UI thread with a WH_GETMESSAGE hook (once per thread), and posts.
/// </summary>
internal sealed class WindowsDirect : IWindowSystem, IDisposable
{
    private const int WH_GETMESSAGE = 3, GCL_STYLE = -26, CS_DBLCLKS = 0x8;
    private const uint WM_NCHITTEST = 0x84, SMTO_ABORTIFHUNG = 0x2, CWP_SKIPINVISIBLE = 0x1, CWP_SKIPTRANSPARENT = 0x4;
    private const int HTCLIENT = 1, HTTRANSPARENT = -1;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private readonly IntPtr _module, _proc;
    private readonly Dictionary<uint, IntPtr> _hooks = new();
    private readonly Dictionary<uint, string> _refused = new();
    private readonly object _gate = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public uint ContextMessage { get; }

    private WindowsDirect(IntPtr module, IntPtr proc)
    {
        _module = module;
        _proc = proc;
        ContextMessage = RegisterWindowMessageW("ClaudeSkydive.Context.v1");
    }

    /// <summary>Loads mchook.dll from next to the daemon; null (with the reason) if it is missing or broken.</summary>
    public static WindowsDirect? TryCreate(out string why)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "mchook.dll");
        if (!File.Exists(path)) { why = $"mchook.dll is not next to the daemon ({path})."; return null; }
        var module = LoadLibraryW(path);
        if (module == IntPtr.Zero) { why = $"mchook.dll could not be loaded (error {Marshal.GetLastWin32Error()})."; return null; }
        var proc = GetProcAddress(module, "McGetMsgProc");
        if (proc == IntPtr.Zero) { why = "mchook.dll has no McGetMsgProc."; return null; }
        why = "mchook.dll loaded";
        return new WindowsDirect(module, proc);
    }

    public WindowTarget? At(PointPx screen)
    {
        var top = WindowFromPoint(new POINT { X = screen.X, Y = screen.Y });
        if (top == IntPtr.Zero) return null;
        // Descend to the deepest visible child under the point: that is the control a real click would hit.
        var w = top;
        for (var depth = 0; depth < 32; depth++)
        {
            var pt = new POINT { X = screen.X, Y = screen.Y };
            ScreenToClient(w, ref pt);
            var child = ChildWindowFromPointEx(w, pt, CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == w) break;
            w = child;
        }
        var tid = GetWindowThreadProcessId(w, out var pid);
        if (tid == 0 || pid == _ownPid) return null;

        var lp = (nint)(((ushort)(short)screen.Y << 16) | (ushort)(short)screen.X);
        var client = true;
        if (SendMessageTimeoutW(w, WM_NCHITTEST, 0, lp, SMTO_ABORTIFHUNG, 50, out var hit) != IntPtr.Zero)
            client = (int)hit is HTCLIENT or HTTRANSPARENT;
        var c = new POINT { X = screen.X, Y = screen.Y };
        ScreenToClient(w, ref c);
        var dbl = ((long)GetClassLongPtrW(w, GCL_STYLE) & CS_DBLCLKS) != 0;
        return new WindowTarget(w, tid, new PointPx(c.X, c.Y), client, dbl);
    }

    public PointPx ToClient(IntPtr hwnd, PointPx screen)
    {
        var p = new POINT { X = screen.X, Y = screen.Y };
        ScreenToClient(hwnd, ref p);
        return new PointPx(p.X, p.Y);
    }

    public bool Prepare(WindowTarget target, out string? why)
    {
        why = null;
        lock (_gate)
        {
            if (_hooks.ContainsKey(target.ThreadId)) return true;
            if (_refused.TryGetValue(target.ThreadId, out why)) return false;
            GetWindowThreadProcessId(target.Hwnd, out var pid);
            if (!Is64Bit(pid))
            {
                _refused[target.ThreadId] = why = "the app is 32-bit; the context hook is 64-bit only.";
                return false;
            }
            var hook = SetWindowsHookExW(WH_GETMESSAGE, _proc, _module, target.ThreadId);
            if (hook == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                _refused[target.ThreadId] = why = err == 5
                    ? "the app runs as administrator; run the daemon as administrator to reach it."
                    : $"the context hook could not be installed (error {err}).";
                return false;
            }
            _hooks[target.ThreadId] = hook;
            Log.Info($"direct input: hook installed in thread {target.ThreadId} (process {pid}).");
            return true;
        }
    }

    public bool Post(IntPtr hwnd, uint message, nuint wParam, nint lParam) => PostMessageW(hwnd, message, wParam, lParam);

    private static bool Is64Bit(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return true; // cannot ask: let the hook attempt decide
        try { return IsWow64Process2(h, out var machine, out _) && machine == 0; }
        finally { CloseHandle(h); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var h in _hooks.Values) UnhookWindowsHookEx(h);
            _hooks.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, POINT pt, uint flags);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessageW(IntPtr hwnd, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, nuint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern nuint GetClassLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int id, IntPtr proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
