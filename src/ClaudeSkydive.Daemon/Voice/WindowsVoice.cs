using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Daemon.Voice;

/// <summary>
/// The default microphone through waveIn, asking Windows for 16 kHz mono 16-bit directly (Windows converts).
/// Blocks of 100 ms; four in flight so nothing is dropped while one is handed on.
/// </summary>
internal sealed class WindowsMicrophone : IMicrophone
{
    private const uint WAVE_MAPPER = 0xFFFFFFFF, CALLBACK_EVENT = 0x50000, WHDR_DONE = 1;
    private const int Buffers = 4;
    private IntPtr _wave;
    private readonly IntPtr[] _headers = new IntPtr[Buffers];
    private readonly IntPtr[] _data = new IntPtr[Buffers];
    private AutoResetEvent? _ready;
    private Thread? _thread;
    private volatile bool _stopping;
    private Action<short[]>? _sink;
    private static readonly int HeaderSize = Marshal.SizeOf<WAVEHDR>();
    private static readonly int FlagsAt = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags));
    private static readonly int RecordedAt = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwBytesRecorded));
    public bool Running => _wave != IntPtr.Zero;

    public void Start(Action<short[]> onAudio)
    {
        if (Running) return;
        _sink = onAudio;
        _stopping = false;
        _ready = new AutoResetEvent(false);
        var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 1, nSamplesPerSec = Pcm.Rate, wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = Pcm.Rate * 2 };
        var r = waveInOpen(out _wave, WAVE_MAPPER, ref fmt, _ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
        if (r != 0)
        {
            _wave = IntPtr.Zero;
            throw new InvalidOperationException(r == 2 ? "no microphone found" : $"the microphone could not be opened (waveIn error {r})");
        }
        var bytes = Pcm.Samples(100) * 2;
        for (var i = 0; i < Buffers; i++)
        {
            _data[i] = Marshal.AllocHGlobal(bytes);
            _headers[i] = Marshal.AllocHGlobal(HeaderSize);
            Marshal.StructureToPtr(new WAVEHDR { lpData = _data[i], dwBufferLength = (uint)bytes }, _headers[i], false);
            waveInPrepareHeader(_wave, _headers[i], (uint)HeaderSize);
            waveInAddBuffer(_wave, _headers[i], (uint)HeaderSize);
        }
        _thread = new Thread(Pump) { IsBackground = true, Name = "microphone" };
        _thread.Start();
        if ((r = waveInStart(_wave)) != 0) { Stop(); throw new InvalidOperationException($"the microphone could not be started (waveIn error {r})"); }
    }

    private void Pump()
    {
        while (!_stopping)
        {
            _ready!.WaitOne(200);
            for (var i = 0; i < Buffers; i++)
            {
                var h = _headers[i];
                if (((uint)Marshal.ReadInt32(h, FlagsAt) & WHDR_DONE) == 0) continue;
                var n = Marshal.ReadInt32(h, RecordedAt) / 2;
                if (n > 0 && !_stopping)
                {
                    var a = new short[n];
                    Marshal.Copy(_data[i], a, 0, n);
                    try { _sink?.Invoke(a); } catch { /* the listener's problem, not the microphone's */ }
                }
                if (_stopping) continue;
                Marshal.WriteInt32(h, FlagsAt, Marshal.ReadInt32(h, FlagsAt) & ~(int)WHDR_DONE);
                waveInAddBuffer(_wave, h, (uint)HeaderSize);
            }
        }
    }

    public void Stop()
    {
        if (!Running) return;
        _stopping = true;
        waveInReset(_wave); // hands every buffer back
        _ready?.Set();
        _thread?.Join(1000);
        for (var i = 0; i < Buffers; i++)
        {
            if (_headers[i] == IntPtr.Zero) continue;
            waveInUnprepareHeader(_wave, _headers[i], (uint)HeaderSize);
            Marshal.FreeHGlobal(_headers[i]); Marshal.FreeHGlobal(_data[i]);
            _headers[i] = _data[i] = IntPtr.Zero;
        }
        waveInClose(_wave);
        _wave = IntPtr.Zero;
        _ready?.Dispose();
        _ready = null;
    }

    public void Dispose() => Stop();

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }

    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr wave, uint device, ref WAVEFORMATEX format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr wave);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr wave);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr wave);
}

/// <summary>
/// The talk key, watched with a low-level keyboard hook (installed on the UI thread, which pumps its messages).
/// Only watched, never swallowed: the key still does what it always did. Our own typing (injected) is ignored.
/// </summary>
internal sealed class WindowsTalkKey : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, LLKHF_INJECTED = 0x10;
    private readonly HookProc _proc;
    private readonly IntPtr _hook;
    private readonly int _vk;
    private bool _held;
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });

    public static readonly IReadOnlyDictionary<string, int> Keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["right_ctrl"] = 0xA3, ["right_control"] = 0xA3, ["right_alt"] = 0xA5, ["right_shift"] = 0xA1,
        ["caps_lock"] = 0x14, ["scroll_lock"] = 0x91, ["pause"] = 0x13, ["insert"] = 0x2D, ["menu"] = 0x5D,
        ["f13"] = 0x7C, ["f14"] = 0x7D, ["f15"] = 0x7E, ["f16"] = 0x7F, ["f17"] = 0x80, ["f18"] = 0x81, ["f19"] = 0x82, ["f20"] = 0x83,
    };

    /// <summary>Must be made on the UI thread.</summary>
    public WindowsTalkKey(string name, Dictation d)
    {
        if (!Keys.TryGetValue(name, out _vk)) throw new ArgumentException($"unknown key '{name}' (one of: {string.Join(", ", Keys.Keys)})");
        _proc = OnKey;
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero) throw new InvalidOperationException($"the keyboard cannot be watched (error {Marshal.GetLastWin32Error()})");
        // The hook must answer at once: the work happens in order, off the UI thread.
        _ = Task.Run(async () =>
        {
            await foreach (var a in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                try { a(); } catch (Exception ex) { Log.Error($"Voice: {ex.Message}"); }
        });
        Down = d.KeyDown; Up = d.KeyUp; Other = d.Cancel;
    }

    private readonly Action Down, Up, Other;

    private IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var vk = Marshal.ReadInt32(lParam);
            var flags = Marshal.ReadInt32(lParam, 8);
            var msg = (int)wParam;
            if ((flags & LLKHF_INJECTED) == 0)
            {
                var down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                var up = msg is WM_KEYUP or WM_SYSKEYUP;
                if (vk == _vk)
                {
                    if (down && !_held) { _held = true; _queue.Writer.TryWrite(Down); }
                    else if (up && _held) { _held = false; _queue.Writer.TryWrite(Up); }
                }
                else if (down && _held) _queue.Writer.TryWrite(Other); // a shortcut such as right ctrl + C
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    public void Dispose()
    {
        UnhookWindowsHookEx(_hook);
        _queue.Writer.TryComplete();
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}

/// <summary>The caption while talking: a small pill at the bottom of the main screen, never taking focus or clicks.</summary>
internal sealed class WindowsCaption : ICaption
{
    private readonly Control _ui;
    private CaptionForm? _form;
    public WindowsCaption(Control ui) { _ui = ui; }

    public void Show(string text, CaptionState state) => OnUi(() =>
    {
        _form ??= new CaptionForm();
        _form.Set(text, state);
    });

    public void Hide() => OnUi(() => _form?.Hide());

    private void OnUi(Action a)
    {
        if (_ui.IsDisposed) return;
        try { _ui.BeginInvoke(a); } catch (InvalidOperationException) { }
    }

    private sealed class CaptionForm : Form
    {
        private string _text = "";
        private CaptionState _state;
        private readonly Font _font;

        public CaptionForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 22, 26);
            ForeColor = Color.White;
            Opacity = 0.92;
            DoubleBuffered = true;
            _font = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Point);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x8000000 /* NOACTIVATE */ | 0x80 /* TOOLWINDOW */ | 0x20 /* TRANSPARENT: clicks go through (layered by Opacity) */;
                return cp;
            }
        }

        public void Set(string text, CaptionState state)
        {
            _state = state;
            var screen = Screen.PrimaryScreen!.WorkingArea;
            var maxW = (int)(screen.Width * 0.6);
            var scale = DeviceDpi / 96f;
            var pad = (int)(48 * scale);
            var shown = text.Length == 0 ? (state == CaptionState.Listening ? "Listening…" : "…") : text;
            // The newest words stay in view: drop from the front.
            using (var g = CreateGraphics())
                while (shown.Length > 2 && g.MeasureString(shown, _font).Width > maxW - pad) shown = "…" + shown[Math.Min(shown.Length - 1, 8)..];
            _text = shown;
            int w, h = (int)(44 * scale);
            using (var g = CreateGraphics()) w = Math.Max((int)(220 * scale), Math.Min(maxW, (int)g.MeasureString(shown, _font).Width + pad));
            Bounds = new Rectangle(screen.X + (screen.Width - w) / 2, screen.Bottom - h - (int)(60 * scale), w, h);
            using (var path = Pill(new Rectangle(0, 0, w, h))) Region = new Region(path);
            if (!Visible) Show();
            Invalidate();
        }

        private static GraphicsPath Pill(Rectangle r)
        {
            var p = new GraphicsPath();
            var d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 90, 180);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            p.CloseFigure();
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var scale = DeviceDpi / 96f;
            var dot = _state switch { CaptionState.Listening => Color.FromArgb(255, 64, 64), CaptionState.Finishing => Color.FromArgb(255, 190, 50),
                CaptionState.Claude => Color.FromArgb(217, 119, 87), _ => Color.FromArgb(180, 180, 180) };
            using (var b = new SolidBrush(dot)) g.FillEllipse(b, 16 * scale, Height / 2f - 6 * scale, 12 * scale, 12 * scale);
            var size = g.MeasureString(_text, _font);
            using var tb = new SolidBrush(_state == CaptionState.Error ? Color.FromArgb(255, 160, 160) : Color.White);
            g.DrawString(_text, _font, tb, 38 * scale, (Height - size.Height) / 2f);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _font.Dispose();
            base.Dispose(disposing);
        }
    }
}
