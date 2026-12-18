using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Host;

/// <summary>gestures.json next to daemon.json: the pairing code (made on first use) and how gestures act here.</summary>
public sealed class GestureSettings
{
    public string Code { get; set; } = "";
    public int Port { get; set; } = GestureLink.DefaultPort;
    /// <summary>person (default): gestures are you - they pause the agents, as your mouse does. hand: a cursor beside the agents.</summary>
    public string Mode { get; set; } = "person";
    /// <summary>Which monitor gestures cover (0 = primary), or -1 for the whole desktop.</summary>
    public int Monitor { get; set; }
    /// <summary>Where to listen: 0.0.0.0 for every network (LAN, VPN, Tailscale); a specific address to narrow it.</summary>
    public string Listen { get; set; } = "0.0.0.0";
    /// <summary>The Cloudflare relay (wss://claude-skydive-relay.YOU.workers.dev): reach this machine through it, no open port needed.</summary>
    public string? Relay { get; set; }
    /// <summary>The relay's RELAY_TOKEN secret, if it was set.</summary>
    public string? RelayToken { get; set; }

    public void Save()
    {
        Directory.CreateDirectory(DaemonInfo.Directory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
    }

    [JsonIgnore] public static string FilePath => Path.Combine(DaemonInfo.Directory, "gestures.json");
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, PropertyNameCaseInsensitive = true };

    /// <summary>The settings, with a pairing code made and saved the first time.</summary>
    public static GestureSettings LoadOrCreate()
    {
        GestureSettings s;
        try { s = File.Exists(FilePath) ? JsonSerializer.Deserialize<GestureSettings>(File.ReadAllText(FilePath), Options) ?? new() : new(); }
        catch { s = new(); }
        if (string.IsNullOrWhiteSpace(s.Code))
        {
            s.Code = GestureLink.NewCode();
            s.Save();
        }
        return s;
    }
}

/// <summary>
/// Gestures arriving from another device, turned into cursor actions here. Moves are merged so the pointer
/// never lags behind the hand; a pinch is a held button (so moving while pinched drags); pointing puts a
/// close-up of that spot into the brains' next look; losing the hand lets go of anything held.
/// </summary>
public sealed class GestureSink : IDisposable
{
    private readonly Arbiter _arbiter;
    private readonly PerceptionHub? _eyes;
    private readonly Func<RectPx> _screen;
    private readonly bool _person;
    private readonly Dictionary<string, int> _cursors = new();
    private readonly object _gate = new();
    private PointPx? _pendingMove;
    private bool _moving;
    // The glide: where the pointer is on its way, how often the hand's points arrive, and a counter any
    // non-move bumps so a glide in flight stops before a press, release or scroll goes in.
    private (double X, double Y)? _glide;
    private DateTime _lastMoveAt;
    private double _interval = 1.0 / 30;
    private int _glideGen;
    private DateTime _laserAt;
    // The page under the finger: where it was touched, and how it is moving.
    private readonly PanScroller _pan = new();
    private bool _panning, _panLoop;
    private PointPx _panAt;
    /// <summary>A wheel step is one line (about 10 pixels) on a Mac, but three lines or more on Windows.</summary>
    private static readonly int WheelPerNotch = OperatingSystem.IsMacOS() ? 5 : 1;
    private readonly SemaphoreSlim _order = new(1, 1);
    private static readonly TimeSpan TouchGrace = TimeSpan.FromMilliseconds(400);
    private readonly ILaserOverlay? _overlay;
    private System.Threading.Timer? _laserTick;
    public LaserModel Laser { get; } = new();
    public event Action<string>? Said;

    public GestureSink(Arbiter arbiter, PerceptionHub? eyes, Func<RectPx> screen, bool person, ILaserOverlay? laser = null)
    {
        _arbiter = arbiter; _eyes = eyes; _screen = screen; _person = person; _overlay = laser;
    }

    /// <summary>Redraw the laser about 60 times a second while anything of it is still visible; one empty frame at the end.</summary>
    private void LaserTick()
    {
        if (_overlay is null) return;
        lock (_gate)
        {
            if (_laserTick is not null) return;
            _laserTick = new System.Threading.Timer(_ =>
            {
                var frame = Laser.Snapshot();
                try { _overlay.Show(frame); } catch { }
                if (frame.IsEmpty)
                    lock (_gate) { _laserTick?.Dispose(); _laserTick = null; }
            }, null, 0, 16);
        }
    }

    private int CursorFor(string device)
    {
        lock (_gate)
        {
            if (_cursors.TryGetValue(device, out var id)) return id;
            var name = _person ? $"you ({device})" : $"gestures ({device})";
            id = (_person ? _arbiter.AcquirePerson(name, "#FFFFFF") : _arbiter.Acquire(name, "#FFFFFF")).Id;
            _cursors[device] = id;
            return id;
        }
    }

    private PointPx ToScreen(GestureEvent e)
    {
        var s = _screen();
        return new PointPx(s.X + (int)Math.Round(e.X * (s.Width - 1)), s.Y + (int)Math.Round(e.Y * (s.Height - 1)));
    }

    public async Task OnEvent(string device, GestureEvent e)
    {
        var at = ToScreen(e);
        // The laser never touches the mouse: agents keep working while you point.
        switch (e.Kind)
        {
            case GestureKind.Laser: Laser.Move(at); _laserAt = DateTime.UtcNow; LaserTick(); return;
            case GestureKind.InkDown: Laser.InkDown(at); LaserTick(); return;
            case GestureKind.InkUp: Laser.InkUp(); LaserTick(); return;
            case GestureKind.LaserOff: Laser.Off(); LaserTick(); return;
            case GestureKind.Touch:
                Laser.Touch(e.Notches);
                if (e.Notches == 1) lock (_gate) _pan.Stop(); // a finger on a gliding page stops it
                LaserTick();
                return;
        }
        var cursor = CursorFor(device);
        if (e.Kind != GestureKind.Move)
            lock (_gate) { _glideGen++; _pendingMove = null; if (e.Kind != GestureKind.Lost) _glide = (at.X, at.Y); }
        // Agents wait while you click, drag or push a page, and a moment after. Not while you only point: a hand
        // in view always points somewhere, and they would never get a turn.
        if (_person && e.Kind is not (GestureKind.Lost or GestureKind.Move or GestureKind.Laser)) _arbiter.NotifyHumanInput(TouchGrace);
        try
        {
            switch (e.Kind)
            {
                case GestureKind.Move:
                    lock (_gate)
                    {
                        var now = DateTime.UtcNow;
                        var gap = (now - _lastMoveAt).TotalSeconds;
                        if (gap is > 0.005 and < 0.2) _interval += (gap - _interval) * 0.2;
                        _lastMoveAt = now;
                        _pendingMove = at;
                        if (_moving || _panLoop) return; // a gliding page keeps the mouse until it rests // the move in flight picks the newest target up
                        _moving = true;
                    }
                    _ = Task.Run(() => MoveLoop(cursor));
                    return;
                case GestureKind.Down when e.Button == MouseButton.Right:
                    await Run(cursor, new ClickGesture { X = at.X, Y = at.Y, Button = MouseButton.Right }).ConfigureAwait(false);
                    return;
                case GestureKind.Up when e.Button == MouseButton.Right:
                    return; // the right click happened on its down
                case GestureKind.Down:
                    await Run(cursor, new PressGesture { X = at.X, Y = at.Y, Button = e.Button }).ConfigureAwait(false);
                    return;
                case GestureKind.Up:
                    await Run(cursor, new ReleaseGesture { X = at.X, Y = at.Y, Button = e.Button }).ConfigureAwait(false);
                    return;
                case GestureKind.Scroll:
                    if (e.Notches != 0) await Run(cursor, new ScrollGesture { X = at.X, Y = at.Y, Dy = Math.Clamp(e.Notches * WheelPerNotch, -50, 50) }).ConfigureAwait(false);
                    return;
                case GestureKind.Pan:
                case GestureKind.PanEnd:
                {
                    var s = _screen();
                    lock (_gate)
                    {
                        _panAt = at;
                        _panning = e.Kind == GestureKind.Pan;
                        if (_panning) _pan.Push(e.DX * s.Width, e.DY * s.Height);
                        else _pan.Fling(e.DX * s.Width, e.DY * s.Height);
                        if (_panLoop) return;
                        _panLoop = true;
                    }
                    _ = Task.Run(() => PanLoop(cursor));
                    return;
                }
                case GestureKind.Pause:
                    if (_arbiter.PauseReason is null) { _arbiter.Pause("paused by an open-palm gesture (hold an open palm again to resume)"); Said?.Invoke("agents paused (open palm)"); }
                    else { _arbiter.Resume(); Said?.Invoke("agents resumed (open palm)"); }
                    return;
                case GestureKind.Stop:
                    lock (_gate) _pan.Stop();
                    _arbiter.EmergencyStop("emergency stop by a fist gesture (an open palm resumes)");
                    Said?.Invoke("emergency stop (fist)");
                    return;
                case GestureKind.Point:
                {
                    var s = _screen();
                    var box = new RectPx(Math.Max(s.X, at.X - 240), Math.Max(s.Y, at.Y - 160), 480, 320);
                    _eyes?.Add(PerceptionEvent.Pointing, $"the user is pointing at ({at.X}, {at.Y}) with a webcam gesture: that is what they mean", new[] { box });
                    Said?.Invoke($"pointing at ({at.X}, {at.Y})");
                    return;
                }
                case GestureKind.Lost:
                    Laser.InkUp();
                    Laser.Touch(0);
                    LaserTick();
                    // Never leave a button held when the hand leaves the camera.
                    foreach (var b in new[] { MouseButton.Left, MouseButton.Right, MouseButton.Middle })
                        try { await Run(cursor, new ReleaseGesture { Button = b }).ConfigureAwait(false); } catch (GestureException) { }
                    return;
            }
        }
        catch (GestureException ex) { Said?.Invoke($"gesture {e.Describe} not done: {ex.Message}"); }
    }

    /// <summary>Moves the page in small steps, about 120 a second, until the finger is off it and it has come to rest.</summary>
    private async Task PanLoop(int cursor)
    {
        var last = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(8).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            int x, y;
            PointPx at;
            lock (_gate)
            {
                (x, y) = _pan.Step(Math.Min((now - last).TotalSeconds, 0.05));
                at = _panAt;
                if (x == 0 && y == 0 && _pan.Idle && !_panning)
                {
                    _panLoop = false;
                    // The mouse catches up with the finger.
                    if (_pendingMove is not null && !_moving) { _moving = true; _ = Task.Run(() => MoveLoop(cursor)); }
                    return;
                }
            }
            last = now;
            if (x != 0 || y != 0)
            {
                if (_person) _arbiter.NotifyHumanInput(TouchGrace);
                try { await Run(cursor, new ScrollGesture { X = at.X, Y = at.Y, PixelX = Math.Clamp(x, -5000, 5000), PixelY = Math.Clamp(y, -5000, 5000) }).ConfigureAwait(false); }
                catch (GestureException) { lock (_gate) _pan.Stop(); }
            }
        }
    }

    /// <summary>
    /// The pointer glides along the hand's path: each new point is reached in small steps spread over the
    /// time until the next one is due (the camera's frame interval), so it never jumps from point to point.
    /// A point that arrives mid-glide is headed for from wherever the pointer has got to, so it follows the
    /// path, not straight lines between far-apart ends. Anything but a move stops the glide first.
    /// </summary>
    private async Task MoveLoop(int cursor)
    {
        const int StepMs = 8;
        while (true)
        {
            PointPx to;
            int gen;
            double interval;
            (double X, double Y) from;
            lock (_gate)
            {
                if (_pendingMove is not { } p) { _moving = false; return; }
                to = p;
                _pendingMove = null;
                gen = _glideGen;
                // With the laser on the mouse goes straight to the dot: a glide would trail behind it.
                interval = DateTime.UtcNow - _laserAt < TimeSpan.FromSeconds(1) ? 0.001 : Math.Clamp(_interval, 0.012, 0.06);
                from = _glide ?? (to.X, to.Y);
            }
            var started = DateTime.UtcNow;
            while (true)
            {
                var t = Math.Clamp((DateTime.UtcNow - started).TotalSeconds / interval, 0, 1);
                var x = from.X + (to.X - from.X) * t;
                var y = from.Y + (to.Y - from.Y) * t;
                bool current;
                // Checked inside the run order, so no glide step can land after a press has gone in.
                try { current = await RunIf(cursor, new HoverGesture { X = (int)Math.Round(x), Y = (int)Math.Round(y), DwellMs = 0 }, () =>
                    {
                        lock (_gate)
                        {
                            if (gen != _glideGen) return false; // a press, release or scroll took over
                            _glide = (x, y);
                            return true;
                        }
                    }).ConfigureAwait(false); }
                catch (GestureException) { current = true; /* off screen or released: the next move tries again */ }
                if (!current) break;
                if (t >= 1) break;
                lock (_gate) if (_pendingMove is not null) break; // the next point is in: head there from here
                await Task.Delay(StepMs).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> RunIf(int cursor, Gesture g, Func<bool> still)
    {
        await _order.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!still()) return false;
            await _arbiter.RunAsync(cursor, g, InputRoute.Real).ConfigureAwait(false);
            return true;
        }
        finally { _order.Release(); }
    }

    /// <summary>Gestures run in the order they came, on the real pointer.</summary>
    private async Task Run(int cursor, Gesture g)
    {
        await _order.WaitAsync().ConfigureAwait(false);
        try { await _arbiter.RunAsync(cursor, g, InputRoute.Real).ConfigureAwait(false); }
        finally { _order.Release(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _laserTick?.Dispose();
            _laserTick = null;
            foreach (var id in _cursors.Values) { try { _arbiter.Release(id); } catch { } }
        }
        try { _overlay?.Show(LaserFrame.Empty); } catch { }
    }
}

/// <summary>Listening for gestures from other devices: the link plus the sink, from gestures.json.</summary>
public sealed class GestureReceiver : IDisposable
{
    private readonly GestureListener? _listener;
    private readonly GestureRelayReceiver? _relay;
    private readonly GestureSink _sink;
    private readonly HoloBridge _holo;
    private readonly VoiceTyper _voice;
    private readonly ClaudeEar? _ear;
    public GestureSettings Settings { get; }

    public GestureReceiver(Arbiter arbiter, PerceptionHub? eyes, Func<List<RectPx>> monitors, GestureSettings settings, ILaserOverlay? laser = null)
    {
        Settings = settings;
        RectPx Screen()
        {
            var all = monitors();
            if (settings.Monitor >= 0 && settings.Monitor < all.Count) return all[settings.Monitor];
            int x0 = all.Min(r => r.X), y0 = all.Min(r => r.Y), x1 = all.Max(r => r.Right), y1 = all.Max(r => r.Bottom);
            return new RectPx(x0, y0, x1 - x0, y1 - y0);
        }
        _sink = new GestureSink(arbiter, eyes, Screen, settings.Mode != "hand", laser);
        _sink.Said += m => { Log.Info($"Gestures: {m}"); eyes?.Add(PerceptionEvent.Note, $"gestures: {m}"); };
        void Say(string m) { Log.Info($"Gestures: {m}"); eyes?.Add(PerceptionEvent.Note, $"gestures: {m}"); }
        // Holo mode: the same link carries the Revit model to the Mac and picks back.
        _holo = new HoloBridge(eyes);
        _holo.Said += m => { Log.Info($"Holo: {m}"); eyes?.Add(PerceptionEvent.Note, $"holo: {m}"); };
        // Voice: what you said on the other device, typed here.
        _voice = new VoiceTyper(arbiter);
        _ear = eyes is null ? null : new ClaudeEar(eyes, () => { try { return arbiter.RealPointer; } catch { return null; } });
        async Task OnMessage(string device, System.Text.Json.Nodes.JsonNode m, GestureLink.Channel ch)
        {
            if (!VoiceMessages.IsVoice(m)) { await _holo.OnMac(device, m, ch).ConfigureAwait(false); return; }
            if (VoiceMessages.TextOf(m) is not { } text) return;
            if (VoiceMessages.IsForClaude(m))
            {
                if (_ear is null) { Say($"an instruction from {device} was not given to Claude: the live pipeline is off here"); return; }
                await _ear.Hear(text, device).ConfigureAwait(false);
                return;
            }
            try { await _voice.Type(text).ConfigureAwait(false); Say($"typed {text.Length} dictated character(s) from {device}"); }
            catch (GestureException ex) { Say($"dictation from {device} not typed: {ex.Message}"); }
        }
        // Direct (LAN, VPN, Tailscale) unless "listen" is "off"; and through the relay when one is set.
        if (!string.Equals(settings.Listen, "off", StringComparison.OrdinalIgnoreCase))
        {
            _listener = new GestureListener(IPAddress.Parse(settings.Listen), settings.Port, settings.Code, _sink.OnEvent);
            _listener.Said += Say;
            _listener.OnMessage = OnMessage;
            _listener.OnChannel = _holo.OnChannel;
        }
        if (!string.IsNullOrWhiteSpace(settings.Relay))
        {
            _relay = new GestureRelayReceiver(settings.Relay, settings.Code, settings.RelayToken, _sink.OnEvent);
            _relay.Said += Say;
            _relay.OnMessage = OnMessage;
            _relay.OnChannel = _holo.OnChannel;
        }
    }

    public int? Port => _listener?.Port;

    public void Start()
    {
        _listener?.Start();
        _relay?.Start();
        Log.Info($"Gestures: {(_listener is null ? "" : $"listening on {Settings.Listen}:{_listener.Port}; ")}" +
                 $"{(_relay is null ? "" : $"through the relay {Settings.Relay}; ")}mode {Settings.Mode}; pairing code {Settings.Code}.");
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _relay?.Dispose();
        _holo.Dispose();
        _voice.Dispose();
        _sink.Dispose();
    }
}
