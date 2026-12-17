using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

/// <summary>
/// A pretend desktop for benchmarks: several app windows, each with an "Edit" button that opens a
/// "Type Properties" dialog after a delay; the dialog has a Width field and an OK button that closes it
/// after a delay. It takes input like a real backend, draws frames for the eyes, and raises UI events.
/// </summary>
internal sealed class SimDesktop : IInputBackend, IDisposable
{
    public sealed class App
    {
        public int Index;
        public RectPx Button, Dialog, Field, Ok;
        public bool Open;
        public bool FieldFocused;
        public string Value = "826";
        public int Edits;
    }

    private readonly PerceptionHub _hub;
    private readonly object _gate = new();
    private readonly Thread _pump;
    private readonly int _openDelay, _closeDelay;
    private volatile bool _stop;
    private PointPx _pointer;
    private Buttons _down;
    private long _seq;

    public List<App> Apps { get; } = new();
    public string Name => "sim";
    public bool DevicePerCursor => true;
    public int MaxCursors { get; set; } = 8;
    public RectPx VirtualScreen => new(0, 0, 3840, 2160);

    public SimDesktop(PerceptionHub hub, int apps, int openDelayMs = 200, int closeDelayMs = 100, int fps = 30)
    {
        _hub = hub;
        _openDelay = openDelayMs;
        _closeDelay = closeDelayMs;
        for (var i = 0; i < apps; i++)
        {
            int x = 100 + (i % 4) * 920, y = 100 + (i / 4) * 1000;
            Apps.Add(new App
            {
                Index = i,
                Button = new RectPx(x, y, 160, 60),
                Dialog = new RectPx(x, y + 120, 800, 600),
                Field = new RectPx(x + 100, y + 300, 400, 60),
                Ok = new RectPx(x + 560, y + 620, 160, 60),
            });
        }
        _pump = new Thread(() =>
        {
            while (!_stop)
            {
                _hub.AddFrame(Render());
                _hub.Tick();
                Thread.Sleep(1000 / fps);
            }
        }) { IsBackground = true };
        _pump.Start();
    }

    public void MovePointer(int cursor, PointPx to) { lock (_gate) _pointer = to; }
    public PointPx GetPointer() { lock (_gate) return _pointer; }

    public void SetButtons(int cursor, PointPx at, Buttons buttons)
    {
        bool released;
        lock (_gate)
        {
            released = _down.HasFlag(Buttons.Left) && !buttons.HasFlag(Buttons.Left);
            _down = buttons;
        }
        if (released) Click(at);
    }

    private void Click(PointPx p)
    {
        foreach (var a in Apps)
        {
            if (!a.Open && a.Button.Contains(p))
                _ = Task.Delay(_openDelay).ContinueWith(_ =>
                {
                    lock (_gate) a.Open = true;
                    _hub.Add(UiKinds.WindowOpened, $"window opened: Type Properties {a.Index}",
                        new[] { a.Dialog }, new UiInfo($"Type Properties {a.Index}", "Window", null, $"Type Properties {a.Index}", a.Dialog, null));
                });
            else if (a.Open && a.Field.Contains(p))
            {
                // Like Windows: one keyboard focus. Clicking a field takes it from every other field.
                lock (_gate) { foreach (var other in Apps) other.FieldFocused = false; a.FieldFocused = true; }
                _hub.Add(UiKinds.Focus, "focus: Width", ui: new UiInfo("Width", "Edit", null, $"Type Properties {a.Index}", a.Field, a.Value));
            }
            else if (a.Open && a.Ok.Contains(p))
                _ = Task.Delay(_closeDelay).ContinueWith(_ =>
                {
                    lock (_gate) { a.Open = false; a.FieldFocused = false; a.Edits++; }
                    _hub.Add(UiKinds.WindowClosed, $"window closed: Type Properties {a.Index}", new[] { a.Dialog },
                        new UiInfo($"Type Properties {a.Index}", "Window", null, $"Type Properties {a.Index}", a.Dialog, null));
                });
        }
    }

    // ---- the same app driven through its accessibility layer (no pointer, no focus), for benchmarks

    /// <summary>Press Edit (opens the dialog after the open delay).</summary>
    public void InvokeEdit(App a) { if (!a.Open) Click(Center(a.Button)); }

    /// <summary>Set the Width field directly, as an accessibility SetValue does.</summary>
    public bool SetWidth(App a, string text)
    {
        lock (_gate) { if (!a.Open) return false; a.Value = text; }
        _hub.Add(UiKinds.Value, $"value: Width = {text}", ui: new UiInfo("Width", "Edit", null, $"Type Properties {a.Index}", a.Field, text));
        return true;
    }

    /// <summary>Press OK (closes the dialog after the close delay).</summary>
    public bool InvokeOk(App a) { lock (_gate) if (!a.Open) return false; Click(Center(a.Ok)); return true; }

    public bool IsOpen(App a) { lock (_gate) return a.Open; }

    public void Wheel(int cursor, PointPx at, int vertical, int horizontal) { }
    public void Key(ushort vk, bool down) { }

    public void Text(string text)
    {
        App? focused;
        lock (_gate)
        {
            focused = Apps.FirstOrDefault(a => a.Open && a.FieldFocused);
            if (focused is not null) focused.Value = text;
        }
        if (focused is not null)
            _hub.Add(UiKinds.Value, $"value: Width = {text}", ui: new UiInfo("Width", "Edit", null, $"Type Properties {focused.Index}", focused.Field, text));
    }

    private Frame Render()
    {
        const int w = 960, h = 540, scale = 4;
        var bgr = new byte[w * h * 3];
        Array.Fill(bgr, (byte)40);
        void Box(RectPx r, byte v)
        {
            for (var y = r.Y / scale; y < Math.Min(h, r.Bottom / scale); y++)
            for (var x = r.X / scale; x < Math.Min(w, r.Right / scale); x++)
            {
                var i = (y * w + x) * 3;
                bgr[i] = bgr[i + 1] = bgr[i + 2] = v;
            }
        }
        lock (_gate)
            foreach (var a in Apps)
            {
                Box(a.Button, 120);
                if (!a.Open) continue;
                Box(a.Dialog, 230);
                Box(a.Field, (byte)(160 + a.Value.Length * 10));
                Box(a.Ok, 90);
            }
        return new Frame(Interlocked.Increment(ref _seq), DateTime.UtcNow, w, h, bgr, VirtualScreen);
    }

    public static PointPx Center(RectPx r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    public void Dispose()
    {
        _stop = true;
        _pump.Join(TimeSpan.FromSeconds(1));
    }
}
