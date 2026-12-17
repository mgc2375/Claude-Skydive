using System.Collections.Concurrent;
using System.Threading.Channels;
using ClaudeSkydive.Direct;

namespace ClaudeSkydive.Tests;

/// <summary>
/// A pretend app with one UI thread, following exactly the rules mchook.dll applies inside a real
/// one: a context message makes its hand active for the next input message; GetCursorPos /
/// GetKeyState / Get-Set-ReleaseCapture answer from the active hand; a hand's mouse messages go to
/// its own captured control. Controls are written like ordinary single-mouse Win32 code.
/// </summary>
internal sealed class FakeApp : IWindowSystem, IDisposable
{
    public abstract class Control
    {
        public IntPtr Hwnd;
        public RectPx Bounds;
        public abstract void Handle(FakeApp app, uint msg, nuint w, nint l);
    }

    /// <summary>A slider written the usual way: capture on press, follow the cursor, release on up.</summary>
    public sealed class Slider : Control
    {
        public int Value;
        public int Moves;
        public override void Handle(FakeApp app, uint msg, nuint w, nint l)
        {
            switch (msg)
            {
                case Wm.LButtonDown: app.SetCapture(Hwnd); break;
                case Wm.MouseMove when app.GetCapture() == Hwnd:
                    Value = app.GetCursorPos().X - Bounds.X; // reads the global cursor, as many controls do
                    Moves++;
                    break;
                case Wm.LButtonUp when app.GetCapture() == Hwnd:
                    Value = app.GetCursorPos().X - Bounds.X;
                    app.ReleaseCapture();
                    break;
            }
        }
    }

    public sealed class Field : Control
    {
        public string Text = "";
        public int Clicks, DoubleClicks;
        public bool CtrlSeen;
        public override void Handle(FakeApp app, uint msg, nuint w, nint l)
        {
            if (msg == Wm.LButtonDown) Clicks++;
            if (msg == Wm.LButtonDblClk) DoubleClicks++;
            if (msg == Wm.Char) Text += (char)w;
            if (msg == Wm.KeyDown && (app.GetKeyState(0x11) & 0x8000) != 0) CtrlSeen = true;
        }
    }

    private const uint Ctx = 0xC123;
    private readonly Channel<(IntPtr Hwnd, uint Msg, nuint W, nint L)> _queue = Channel.CreateUnbounded<(IntPtr, uint, nuint, nint)>();
    private readonly Dictionary<IntPtr, Control> _controls = new();
    private readonly Dictionary<int, (PointPx Pt, IntPtr Capture)> _hands = new();
    private readonly Task _loop;
    private (int Hand, uint Flags)? _armed;
    private int _active;
    public ConcurrentQueue<string> Log { get; } = new();
    public int Processed;
    public const uint Thread = 7;

    public FakeApp(params Control[] controls)
    {
        var id = 100;
        foreach (var c in controls) { c.Hwnd = (IntPtr)(id++); _controls[c.Hwnd] = c; }
        _loop = Task.Run(Loop);
    }

    // --- the hooked functions, as mchook.dll answers them
    public PointPx GetCursorPos() => _hands.TryGetValue(_active, out var h) ? h.Pt : new PointPx(-1, -1);
    public IntPtr GetCapture() => _hands.TryGetValue(_active, out var h) ? h.Capture : IntPtr.Zero;
    public void SetCapture(IntPtr w) { if (_hands.TryGetValue(_active, out var h)) _hands[_active] = (h.Pt, w); }
    public void ReleaseCapture() { if (_hands.TryGetValue(_active, out var h)) _hands[_active] = (h.Pt, IntPtr.Zero); }
    private nuint _buttonsMods;
    public short GetKeyState(int vk) => vk == 0x11 && ((_buttonsMods >> 16) & 2) != 0 ? unchecked((short)0x8000) : (short)0;

    private async Task Loop()
    {
        await foreach (var (hwnd, msg, w, l) in _queue.Reader.ReadAllAsync())
        {
            if (msg == Ctx)
            {
                var hand = (int)(w & 0x3F);
                var pt = new PointPx((int)((long)l & 0xFFFFFFFF), (int)((long)l >> 32));
                _hands[hand] = (pt, _hands.TryGetValue(hand, out var old) ? old.Capture : IntPtr.Zero);
                _armed = (hand, (uint)w);
                continue;
            }
            var target = hwnd;
            if (_armed is { } a)
            {
                _active = a.Hand;
                _buttonsMods = a.Flags;
                _armed = null;
                if (_hands[a.Hand].Capture is var cap && cap != IntPtr.Zero && msg >= Wm.MouseMove && msg <= Wm.MouseHWheel) target = cap;
            }
            else _active = 0;
            Log.Enqueue($"{_active}:{msg:X}@{target}");
            _controls[target].Handle(this, msg, w, l);
            Interlocked.Increment(ref Processed);
            await Task.Yield(); // let posters interleave with processing, like a real queue
        }
    }

    // --- IWindowSystem
    public uint ContextMessage => Ctx;
    public WindowTarget? At(PointPx p)
    {
        var c = _controls.Values.FirstOrDefault(c => c.Bounds.Contains(p));
        if (c is null) return null;
        var frame = p.Y < 50; // pretend the top 50 px are a title bar
        return new WindowTarget(c.Hwnd, Thread, new PointPx(p.X - c.Bounds.X, p.Y - c.Bounds.Y), !frame, c is Field);
    }
    public PointPx ToClient(IntPtr hwnd, PointPx p) { var b = _controls[hwnd].Bounds; return new PointPx(p.X - b.X, p.Y - b.Y); }
    public bool Prepare(WindowTarget t, out string? why) { why = null; return true; }
    public bool Post(IntPtr hwnd, uint message, nuint w, nint l) => _queue.Writer.TryWrite((hwnd, message, w, l));

    public async Task Drain(int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var last = -1;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(30);
            if (Processed == last && _queue.Reader.Count == 0) return;
            last = Processed;
        }
    }

    public void Dispose() => _queue.Writer.TryComplete();
}

public class DirectInputTests
{
    private static DragGesture Drag(int x0, int x1, int y) => new() { Path = { new[] { x0, y }, new[] { x1, y } } };

    [Fact]
    public async Task Two_hands_drag_two_sliders_in_the_same_window_at_the_same_time()
    {
        var a = new FakeApp.Slider { Bounds = new RectPx(0, 100, 1000, 40) };
        var b = new FakeApp.Slider { Bounds = new RectPx(0, 200, 1000, 40) };
        using var app = new FakeApp(a, b);
        var direct = new DirectInput(app) { DragStepPx = 10, DragStepMs = 1 };

        await Task.WhenAll(
            direct.RunAsync(1, Drag(100, 700, 120), false, default),
            direct.RunAsync(2, Drag(900, 250, 220), false, default));
        await app.Drain();

        Assert.Equal(700, a.Value);
        Assert.Equal(250, b.Value);
        Assert.True(a.Moves > 20 && b.Moves > 20);
        // They really ran together: the app's single queue alternates between the hands, and neither corrupted the other.
        var hands = app.Log.Select(l => l[0]).ToList();
        var switches = hands.Zip(hands.Skip(1)).Count(p => p.First != p.Second);
        Assert.True(switches > 10, $"the two drags were not interleaved ({switches} switches)");
    }

    [Fact]
    public async Task Two_hands_type_into_two_fields_of_one_window_without_mixing()
    {
        var f1 = new FakeApp.Field { Bounds = new RectPx(0, 100, 400, 30) };
        var f2 = new FakeApp.Field { Bounds = new RectPx(500, 100, 400, 30) };
        using var app = new FakeApp(f1, f2);
        var direct = new DirectInput(app);
        await Task.WhenAll(
            direct.RunAsync(1, new TypeGesture { Text = "FD30S on door D-14", FocusX = 10, FocusY = 110 }, false, default),
            direct.RunAsync(2, new TypeGesture { Text = "926 x 2040", FocusX = 510, FocusY = 110 }, false, default));
        await app.Drain();
        Assert.Equal("FD30S on door D-14", f1.Text);
        Assert.Equal("926 x 2040", f2.Text);
    }

    [Fact]
    public async Task Every_input_message_carries_its_hand_and_double_clicks_are_real_double_clicks()
    {
        var f = new FakeApp.Field { Bounds = new RectPx(0, 100, 400, 30) };
        using var app = new FakeApp(f);
        var direct = new DirectInput(app);
        await direct.RunAsync(3, new ClickGesture { X = 50, Y = 110, Count = 2 }, false, default);
        await direct.RunAsync(3, new KeysGesture { Combo = "ctrl+a" }, false, default);
        await app.Drain();
        Assert.All(app.Log, l => Assert.StartsWith("3:", l));
        Assert.Equal(1, f.Clicks);
        Assert.Equal(1, f.DoubleClicks);
        Assert.True(f.CtrlSeen, "the app saw Ctrl held for this hand's key press");
        Assert.Equal("", f.Text); // ctrl+a is a command, not text
    }

    [Fact]
    public async Task Frames_and_empty_space_are_not_direct_targets()
    {
        var f = new FakeApp.Field { Bounds = new RectPx(0, 0, 400, 400) };
        using var app = new FakeApp(f);
        var direct = new DirectInput(app);
        await Assert.ThrowsAsync<NotDirectException>(() => direct.RunAsync(1, new ClickGesture { X = 10, Y = 10 }, false, default)); // title bar
        await Assert.ThrowsAsync<NotDirectException>(() => direct.RunAsync(1, new ClickGesture { X = 900, Y = 900 }, false, default)); // nothing there
        await Assert.ThrowsAsync<NotDirectException>(() => direct.RunAsync(1, new TypeGesture { Text = "x" }, false, default)); // nowhere to type
    }

    [Fact]
    public async Task The_arbiter_runs_direct_hands_without_turns_and_falls_back_in_auto()
    {
        var a = new FakeApp.Slider { Bounds = new RectPx(0, 100, 1000, 40) };
        var b = new FakeApp.Slider { Bounds = new RectPx(0, 200, 1000, 40) };
        using var app = new FakeApp(a, b);
        var backend = new FakeBackend { MaxCursors = 4 };
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 })
        {
            Direct = new DirectInput(app) { DragStepPx = 10, DragStepMs = 2 },
            DefaultRoute = InputRoute.Auto,
        };
        var h1 = arbiter.Acquire("hand 1").Id;
        var h2 = arbiter.Acquire("hand 2").Id;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(arbiter.RunAsync(h1, Drag(100, 700, 120)), arbiter.RunAsync(h2, Drag(900, 250, 220)));
        await app.Drain();
        Assert.Equal(700, a.Value);
        Assert.Equal(250, b.Value);
        Assert.Empty(backend.Events); // the shared cursor never moved

        // Auto: a click on a title bar cannot go direct, so it uses the real cursor instead.
        var r = await arbiter.RunAsync(h1, new ClickGesture { X = 10, Y = 10 });
        Assert.Contains("1:move 10,10", backend.Events);

        // Direct only: the same click fails instead of touching the real cursor.
        var ex = await Assert.ThrowsAsync<GestureException>(() => arbiter.RunAsync(h2, new ClickGesture { X = 10, Y = 10 }, InputRoute.Direct));
        Assert.Contains("Direct input could not", ex.Message);
    }

    [Fact]
    public async Task Concurrent_route_flags_the_context()
    {
        var f = new FakeApp.Field { Bounds = new RectPx(0, 100, 400, 30) };
        var flags = new ConcurrentBag<nuint>();
        var ws = new RecordingWindows(f.Bounds);
        var direct = new DirectInput(ws);
        await direct.RunAsync(1, new ClickGesture { X = 5, Y = 110 }, true, default);
        Assert.All(ws.Contexts, w => Assert.True((w & DirectInput.ConcurrentFlag) != 0));
        await direct.RunAsync(1, new ClickGesture { X = 5, Y = 110 }, false, default);
        Assert.Contains(ws.Contexts, w => (w & DirectInput.ConcurrentFlag) == 0);
    }

    private sealed class RecordingWindows : IWindowSystem
    {
        private readonly RectPx _r;
        public ConcurrentQueue<nuint> Contexts { get; } = new();
        public RecordingWindows(RectPx r) => _r = r;
        public uint ContextMessage => 0xC000;
        public WindowTarget? At(PointPx p) => _r.Contains(p) ? new WindowTarget(1, 1, p, true, false) : null;
        public PointPx ToClient(IntPtr h, PointPx p) => p;
        public bool Prepare(WindowTarget t, out string? why) { why = null; return true; }
        public bool Post(IntPtr h, uint m, nuint w, nint l) { if (m == ContextMessage) Contexts.Enqueue(w); return true; }
    }
}
