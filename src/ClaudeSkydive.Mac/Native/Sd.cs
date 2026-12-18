using System.Runtime.InteropServices;

namespace ClaudeSkydive.Mac.Native;

/// <summary>libskydive.dylib (native/mac/skydive_mac.m). Strings are UTF-8; every returned buffer is freed here.</summary>
internal static unsafe class Sd
{
    private const string Lib = "libskydive";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void UiCallback(int kind, IntPtr json);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void TapCallback(int what);

    [DllImport(Lib)] public static extern int sd_version();
    [DllImport(Lib)] private static extern void sd_free(IntPtr p);
    [DllImport(Lib)] private static extern IntPtr sd_last_error();

    [DllImport(Lib)] public static extern int sd_ax_trusted(int prompt);
    [DllImport(Lib)] public static extern int sd_screen_access(int request);

    [DllImport(Lib)] private static extern int sd_displays(double* outRects, int max);
    [DllImport(Lib)] private static extern int sd_capture(double x, double y, double w, double h, int outW, int outH, byte* bgra);
    [DllImport(Lib)] public static extern void sd_capture_exclude_self(int exclude);
    [DllImport(Lib)] private static extern int sd_encode(byte* bgra, int w, int h, int png, int quality, out IntPtr data, out int length);
    [DllImport(Lib)] private static extern IntPtr sd_ocr(byte* bgra, int w, int h);
    [DllImport(Lib)] private static extern void sd_draw_text(byte* bgra, int w, int h, int x, int y, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int rgb, double size);

    [DllImport(Lib)] private static extern int sd_pid_at(double x, double y, out long window, byte* name, int nameLen);
    [DllImport(Lib)] public static extern int sd_secure_input();
    [DllImport(Lib)] public static extern void sd_cursor(out double x, out double y);
    [DllImport(Lib)] public static extern void sd_mouse(int pid, long window, int kind, double x, double y, int button, int clicks, int mods, long marker);
    [DllImport(Lib)] public static extern void sd_scroll_px(double x, double y, int dy, int dx, int mods, long marker);
    [DllImport(Lib)] public static extern void sd_scroll(int pid, long window, double x, double y, int dy, int dx, int mods, long marker);
    [DllImport(Lib)] public static extern void sd_key(int pid, int keycode, int down, int mods, long marker);
    [DllImport(Lib)] public static extern void sd_text(int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, long marker);

    [DllImport(Lib)] private static extern IntPtr sd_ax_at(double x, double y);
    [DllImport(Lib)] private static extern IntPtr sd_ax_find([MarshalAs(UnmanagedType.LPUTF8Str)] string query, int max);
    [DllImport(Lib)] private static extern IntPtr sd_ax_tree([MarshalAs(UnmanagedType.LPUTF8Str)] string? rootId, [MarshalAs(UnmanagedType.LPUTF8Str)] string? window, int depth, int max);
    [DllImport(Lib)] private static extern IntPtr sd_ax_focused();
    [DllImport(Lib)] private static extern IntPtr sd_ax_parent([MarshalAs(UnmanagedType.LPUTF8Str)] string id);
    [DllImport(Lib)] private static extern IntPtr sd_ax_do([MarshalAs(UnmanagedType.LPUTF8Str)] string id, [MarshalAs(UnmanagedType.LPUTF8Str)] string action, [MarshalAs(UnmanagedType.LPUTF8Str)] string? value);

    [DllImport(Lib)] public static extern int sd_watch_ui(UiCallback cb);
    [DllImport(Lib)] public static extern int sd_tap(TapCallback cb, long marker, int ignoreMouse);
    [DllImport(Lib)] private static extern int sd_drv_open(int count, uint* info);
    [DllImport(Lib)] public static extern int sd_drv_report(uint cursor, ushort x, ushort y, byte buttons, sbyte wheel, sbyte hwheel);
    [DllImport(Lib)] public static extern void sd_drv_close();
    [DllImport(Lib)] public static extern void sd_warp(double x, double y);
    [DllImport(Lib)] public static extern int sd_hid_watch(TapCallback cb, int ourVendor);

    /// <summary>Connect to the virtual mouse driver: (version, mice, vendor, product base), or null with the reason.</summary>
    public static (uint Version, uint Count, uint Vendor, uint ProductBase)? DriverOpen(int count, out string why)
    {
        var info = stackalloc uint[4];
        if (sd_drv_open(count, info) != 0) { why = LastError; return null; }
        why = "";
        return (info[0], info[1], info[2], info[3]);
    }
    [DllImport(Lib)] public static extern void sd_overlay([MarshalAs(UnmanagedType.LPUTF8Str)] string cursorsJson);
    [DllImport(Lib)] public static extern void sd_run();
    [DllImport(Lib)] public static extern void sd_stop();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void FrameCallback(IntPtr bgra, int width, int height, int stride);
    [DllImport(Lib)] public static extern void sd_laser([MarshalAs(UnmanagedType.LPUTF8Str)] string frameJson);
    [DllImport(Lib)] public static extern int sd_camera_access(int request);
    [DllImport(Lib)] public static extern int sd_camera_start(int width, int height, FrameCallback cb);
    [DllImport(Lib)] public static extern void sd_camera_stop();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void FaceCallback(float cx, float cy, float w, float h, float yaw, float pitch, float roll, float confidence);
    [DllImport(Lib)] public static extern void sd_face_track(FaceCallback? cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AudioCallback(short* samples, int count);
    [DllImport(Lib)] public static extern int sd_mic_access(int request);
    [DllImport(Lib)] public static extern int sd_mic_start(AudioCallback cb);
    [DllImport(Lib)] public static extern void sd_mic_stop();
    [DllImport(Lib)] public static extern int sd_talk_key(int keycode, TapCallback cb);
    [DllImport(Lib)] public static extern int sd_chat_send([MarshalAs(UnmanagedType.LPUTF8Str)] string bundleId, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Lib)] public static extern void sd_caption([MarshalAs(UnmanagedType.LPUTF8Str)] string? text, int state);
    [DllImport(Lib)] public static extern void sd_test_window();
    [DllImport(Lib)] private static extern IntPtr sd_test_state();

    /// <summary>Tags every event we post, so the event tap can tell ours from a person's.</summary>
    public const long Marker = 0x5359_4456_4544; // "SKYDVD"

    public static string LastError => Marshal.PtrToStringUTF8(sd_last_error()) is { Length: > 0 } e ? e : "unknown error";

    private static string? Take(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { sd_free(p); }
    }

    public static List<RectPx> Displays()
    {
        var buf = stackalloc double[64];
        var n = sd_displays(buf, 16);
        var list = new List<RectPx>(n);
        for (var i = 0; i < n; i++)
            list.Add(new RectPx((int)Math.Round(buf[i * 4]), (int)Math.Round(buf[i * 4 + 1]), (int)Math.Round(buf[i * 4 + 2]), (int)Math.Round(buf[i * 4 + 3])));
        return list;
    }

    /// <summary>A region of the screen, scaled to w x h, as BGRA.</summary>
    public static byte[] Capture(RectPx region, int w, int h)
    {
        var bgra = new byte[w * h * 4];
        fixed (byte* p = bgra)
            if (sd_capture(region.X, region.Y, region.Width, region.Height, w, h, p) != 0)
                throw new GestureException(ErrorCodes.Failed, $"screen capture failed: {LastError}");
        return bgra;
    }

    public static byte[] Encode(byte[] bgra, int w, int h, bool png, int quality)
    {
        fixed (byte* p = bgra)
        {
            if (sd_encode(p, w, h, png ? 1 : 0, quality, out var data, out var length) != 0)
                throw new InvalidOperationException($"image encoding failed: {LastError}");
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, length);
                return bytes;
            }
            finally { sd_free(data); }
        }
    }

    public static string? Ocr(byte[] bgra, int w, int h)
    {
        fixed (byte* p = bgra) return Take(sd_ocr(p, w, h));
    }

    public static void DrawText(byte[] bgra, int w, int h, int x, int y, string text, int rgb, double size)
    {
        fixed (byte* p = bgra) sd_draw_text(p, w, h, x, y, text, rgb, size);
    }

    public static (int Pid, long Window, string App) PidAt(double x, double y)
    {
        var name = stackalloc byte[256];
        var pid = sd_pid_at(x, y, out var window, name, 256);
        return (pid, window, Marshal.PtrToStringUTF8((IntPtr)name) ?? "");
    }

    public static string? AxAt(double x, double y) => Take(sd_ax_at(x, y));
    public static string? AxFind(string query, int max) => Take(sd_ax_find(query, max));
    public static string? AxTree(string? root, string? window, int depth, int max) => Take(sd_ax_tree(root, window, depth, max));
    public static string? AxFocused() => Take(sd_ax_focused());
    public static string? AxParent(string id) => Take(sd_ax_parent(id));
    public static string? AxDo(string id, string action, string? value) => Take(sd_ax_do(id, action, value));
    public static string? TestState() => Take(sd_test_state());
}
