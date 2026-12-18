namespace ClaudeSkydive;

public sealed record ArbiterOptions
{
    /// <summary>How long a click holds the button. Long enough for every app to see a press, short enough not to read as a hold.</summary>
    public int ClickHoldMs { get; init; } = 12;
    /// <summary>Gap between the clicks of a double click (well inside Windows' double-click time).</summary>
    public int MultiClickGapMs { get; init; } = 30;
    /// <summary>Intermediate pointer moves during a drag: every DragStepPx, at most DragMaxSteps per segment.</summary>
    public int DragStepPx { get; init; } = 32;
    public int DragMaxSteps { get; init; } = 24;
    public int DragStepMs { get; init; } = 3;
    /// <summary>Pause after every gesture so the application can react before the next cursor acts.</summary>
    public int SettleMs { get; init; } = 15;
    /// <summary>How far the real pointer may be from where it was sent before a gesture is refused.</summary>
    public int PointerTolerancePx { get; init; } = 1;
    /// <summary>How long a gesture may wait for its turn.</summary>
    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A cursor holding a button with no activity for this long has it released for it.</summary>
    public TimeSpan GrabTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>After a person touches the real mouse or keyboard, agents wait this long.</summary>
    public TimeSpan HumanGrace { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// How a cursor's input reaches apps. Real: Windows' one shared cursor, gestures take turns. Direct:
/// posted straight to the target window with a per-hand context (mchook.dll), no turns, no shared
/// cursor. Concurrent: direct, and the app runs the handler on a worker thread at the same time as
/// anything else. Access: through the app's accessibility layer only (a click presses the control,
/// typing sets the field), no pointer at all. Auto: direct where the target allows it, then the
/// accessibility layer, otherwise real.
/// </summary>
public enum InputRoute { Real, Auto, Direct, Concurrent, Access }

public sealed record CursorInfo(int Id, string Name, string Color, PointPx Position, Buttons Held, int Queued, bool Acting);

public sealed record GestureResult(int Cursor, string Gesture, PointPx Position, Buttons Held, long WaitedMs, long RanMs);

public sealed class GestureException : Exception
{
    public string Code { get; }
    public GestureException(string code, string message) : base(message) => Code = code;
}

/// <summary>
/// Many logical cursors, one real input stream. Each cursor moves freely as its own marker; when it
/// acts (click, drag, type...), its gesture runs as one atomic unit on the real pointer and keyboard,
/// so two cursors' clicks are never interleaved and a drag is never broken by another cursor.
/// A cursor that presses and holds a button owns the stream until it releases.
/// Every pointer move is checked against where the pointer really went before any button goes down.
/// </summary>
public sealed class Arbiter : IDisposable
{
    private static readonly string[] Palette =
        { "#E5484D", "#3E63DD", "#30A46C", "#F76B15", "#8E4EC6", "#12A594", "#D6409F", "#FFC53D" };

    private readonly IInputBackend _backend;
    private readonly Dictionary<int, InputRoute> _routes = new();

    /// <summary>Direct input (posted messages + in-app contexts); null where it is not available.</summary>
    public Direct.IDirectRoute? Direct { get; set; }
    public InputRoute DefaultRoute { get; set; } = InputRoute.Real;

    /// <summary>The accessibility layer, for ui gestures and as a fallback route; null where it is not available.</summary>
    public Access.AccessInput? Access { get; set; }

    /// <summary>Local sight (text and image targets); null where it is not available.</summary>
    public Sight.Finder? Finder
    {
        get => _finder;
        set
        {
            _finder = value;
            if (Direct is not null) Direct.Resolve = value is null ? null : (g, ct) => Sight.Targets.ResolveAsync(g, value, ct);
        }
    }
    private Sight.Finder? _finder;

    public void SetRoute(int cursor, InputRoute route) { lock (_lock) _routes[cursor] = route; }

    public InputRoute RouteOf(int cursor) { lock (_lock) return _routes.TryGetValue(cursor, out var r) ? r : DefaultRoute; }
    private readonly ArbiterOptions _o;
    private readonly object _lock = new();
    private readonly Dictionary<int, CursorState> _cursors = new();
    private readonly LinkedList<WorkItem> _queue = new();
    private readonly Thread _worker;
    private int? _grabHolder;
    private DateTime _grabActivity;
    private DateTime _humanUntil = DateTime.MinValue;
    private string? _pauseReason;
    private int? _acting;
    private bool _disposed;

    public event Action<IReadOnlyList<CursorInfo>>? CursorsChanged;

    public Arbiter(IInputBackend backend, ArbiterOptions? options = null)
    {
        _backend = backend;
        _o = options ?? new ArbiterOptions();
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "claude-skydive arbiter" };
        _worker.Start();
    }

    public IInputBackend Backend => _backend;

    // ------------------------------------------------------------------ cursors

    /// <summary>
    /// A cursor that is a person (gesture control): it is never held back by the pauses that a person's
    /// own input causes (that would stop them stopping themselves), and its gestures go first.
    /// </summary>
    public CursorInfo AcquirePerson(string name, string? color = null)
    {
        var info = Acquire(name, color);
        lock (_lock) _cursors[info.Id].Person = true;
        return info;
    }

    public bool IsPerson(int cursor) { lock (_lock) return _cursors.TryGetValue(cursor, out var c) && c.Person; }

    public CursorInfo Acquire(string name, string? color = null)
    {
        CursorInfo info;
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Arbiter));
            var id = Enumerable.Range(1, _backend.MaxCursors).FirstOrDefault(i => !_cursors.ContainsKey(i));
            if (id == 0)
                throw new GestureException(ErrorCodes.Busy, $"All {_backend.MaxCursors} cursors are in use.");
            var screen = _backend.VirtualScreen;
            var start = new PointPx(screen.X + screen.Width / 2 + (id - 1) * 40, screen.Y + screen.Height / 2 + (id - 1) * 40);
            var c = new CursorState(id, string.IsNullOrWhiteSpace(name) ? $"cursor {id}" : name.Trim(), color ?? Palette[(id - 1) % Palette.Length], start);
            _cursors[id] = c;
            info = Info(c);
        }
        RaiseChanged();
        return info;
    }

    /// <summary>Lets go of anything the cursor holds, drops its queued gestures and frees the slot.</summary>
    public void Release(int id)
    {
        WorkItem? releaseItem = null;
        lock (_lock)
        {
            if (!_cursors.TryGetValue(id, out var c)) return;
            foreach (var w in _queue.Where(w => w.Cursor == id).ToList())
            {
                _queue.Remove(w);
                w.Fail(new GestureException(ErrorCodes.NoCursor, "The cursor was released."));
            }
            if (c.Held != Buttons.None)
            {
                releaseItem = new WorkItem(id, null, DateTime.UtcNow + TimeSpan.FromSeconds(10)) { ReleaseAll = true };
                _queue.AddFirst(releaseItem);
                Monitor.PulseAll(_lock);
            }
        }
        if (releaseItem is not null)
        {
            try { releaseItem.Task.Wait(TimeSpan.FromSeconds(10)); } catch { /* reported by the item */ }
        }
        lock (_lock)
        {
            _cursors.Remove(id);
            if (_grabHolder == id) _grabHolder = null;
            Monitor.PulseAll(_lock);
        }
        RaiseChanged();
    }

    public IReadOnlyList<CursorInfo> List()
    {
        lock (_lock) return _cursors.Values.OrderBy(c => c.Id).Select(Info).ToList();
    }

    public CursorInfo? Get(int id)
    {
        lock (_lock) return _cursors.TryGetValue(id, out var c) ? Info(c) : null;
    }

    // ------------------------------------------------------------------ pausing

    /// <summary>A person used the real mouse or keyboard: agents hold off for a moment.</summary>
    /// <param name="grace">How long; omitted = HumanGrace.</param>
    public void NotifyHumanInput(TimeSpan? grace = null)
    {
        lock (_lock)
        {
            var until = DateTime.UtcNow + (grace ?? _o.HumanGrace);
            if (until > _humanUntil) _humanUntil = until;
            Monitor.PulseAll(_lock);
        }
    }

    public void Pause(string reason)
    {
        lock (_lock) { _pauseReason = reason; Monitor.PulseAll(_lock); }
        RaiseChanged();
    }

    public void Resume()
    {
        lock (_lock) { _pauseReason = null; Monitor.PulseAll(_lock); }
        RaiseChanged();
    }

    public string? PauseReason { get { lock (_lock) return _pauseReason; } }

    /// <summary>Pause, drop every queued gesture and let go of every held button.</summary>
    public void EmergencyStop(string reason)
    {
        lock (_lock)
        {
            _pauseReason = reason;
            foreach (var w in _queue.Where(w => !w.ReleaseAll).ToList())
            {
                _queue.Remove(w);
                if (_cursors.TryGetValue(w.Cursor, out var c)) c.Queued--;
                w.Fail(new GestureException(ErrorCodes.Paused, $"Stopped: {reason}. Nothing was done."));
            }
            foreach (var c in _cursors.Values.Where(c => c.Held != Buttons.None))
                _queue.AddFirst(new WorkItem(c.Id, null, DateTime.UtcNow + TimeSpan.FromSeconds(10)) { ReleaseAll = true });
            Monitor.PulseAll(_lock);
        }
        RaiseChanged();
    }

    // ------------------------------------------------------------------ gestures

    public Task<GestureResult> RunAsync(int cursor, Gesture gesture, CancellationToken ct = default) =>
        RunAsync(cursor, gesture, null, ct);

    /// <summary>Run a gesture, by the given route (or the cursor's own).</summary>
    public Task<GestureResult> RunAsync(int cursor, Gesture gesture, InputRoute? route, CancellationToken ct = default)
    {
        Validate(gesture);
        if (gesture is WaitGesture)
            throw new GestureException(ErrorCodes.BadRequest, "wait is only a sequence step.");
        var r = route ?? RouteOf(cursor);
        if (gesture is UiGesture ui) return RunAccessAsync(cursor, ui, ui, ct);
        if (gesture is SequenceGesture { Parallel: true } together) return RunTogetherAsync(cursor, together, ct);
        if (gesture is SequenceGesture mixed && mixed.Steps.Any(st => st is UiGesture)) return RunMixedAsync(cursor, mixed, r, ct);
        if (r == InputRoute.Access)
        {
            var means = ClaudeSkydive.Access.AccessInput.Translate(gesture)
                ?? throw new GestureException(ErrorCodes.BadRequest, $"{gesture.Describe} has no accessibility equivalent (only a left click and typing into a field do); use another route.");
            return RunAccessAsync(cursor, means, gesture, ct);
        }
        if (r != InputRoute.Real && Direct is not null && gesture.UsesInput && Direct.Handles(gesture))
        {
            if (Direct.Resolve is null && _finder is not null) Direct.Resolve = (g, c) => Sight.Targets.ResolveAsync(g, _finder, c);
            return RunDirectAsync(cursor, gesture, r, ct);
        }
        // A single gesture with targets is resolved before it queues; sequence steps as they run.
        if (gesture is not SequenceGesture && Sight.Targets.Has(gesture)) return ResolveThenEnqueue(cursor, gesture, ct);
        if (gesture is SequenceGesture { Atomic: false } loose) return RunStepsAsync(cursor, loose, ct);
        return Enqueue(cursor, gesture, ct);
    }

    /// <summary>A non-atomic sequence: each step queues separately, so other cursors can act in between.</summary>
    private async Task<GestureResult> RunStepsAsync(int cursor, SequenceGesture seq, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long waited = 0;
        GestureResult? last = null;
        for (var i = 0; i < seq.Steps.Count; i++)
        {
            var step = seq.Steps[i];
            try
            {
                if (step is WaitGesture w) { await Task.Delay(w.Ms, ct); continue; }
                last = await Enqueue(cursor, step, ct);
                waited += last.WaitedMs;
            }
            catch (GestureException ex)
            {
                throw new GestureException(ex.Code, StepFailure(i, step, ex.Message));
            }
        }
        var c = Get(cursor) ?? throw new GestureException(ErrorCodes.NoCursor, "The cursor was released.");
        return new GestureResult(cursor, seq.Describe, c.Position, c.Held, waited, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// A sequence with ui steps: each step by its own route, in order. Ui steps need no turn; the
    /// pointer and keyboard steps around them take theirs.
    /// </summary>
    private async Task<GestureResult> RunMixedAsync(int cursor, SequenceGesture seq, InputRoute route, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long waited = 0;
        for (var i = 0; i < seq.Steps.Count; i++)
        {
            var step = seq.Steps[i];
            try
            {
                if (step is WaitGesture w) { await Task.Delay(w.Ms, ct).ConfigureAwait(false); continue; }
                waited += (await RunAsync(cursor, step, route, ct).ConfigureAwait(false)).WaitedMs;
            }
            catch (GestureException ex)
            {
                throw new GestureException(ex.Code, StepFailure(i, step, ex.Message));
            }
        }
        var c = Get(cursor) ?? throw new GestureException(ErrorCodes.NoCursor, "The cursor was released.");
        return new GestureResult(cursor, seq.Describe, c.Position, c.Held, waited, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Ui steps all at once (filling a form, ticking a column of boxes). Every step is tried; the
    /// reply says which failed, so the others are not lost to one bad name.
    /// </summary>
    private async Task<GestureResult> RunTogetherAsync(int cursor, SequenceGesture seq, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var runs = seq.Steps.Select(st => RunAccessAsync(cursor, (UiGesture)st, st, ct)).ToList();
        try { await Task.WhenAll(runs).ConfigureAwait(false); }
        catch { /* each is reported below */ }
        var failed = runs.Select((t, i) => (t, i)).Where(x => !x.t.IsCompletedSuccessfully).ToList();
        if (failed.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var why = failed.Select(x => $"step {x.i + 1} ({seq.Steps[x.i].Describe}): {x.t.Exception?.GetBaseException().Message}");
            throw new GestureException(failed.Any(x => x.t.Exception?.GetBaseException() is GestureException { Code: ErrorCodes.Paused }) ? ErrorCodes.Paused : ErrorCodes.Failed,
                $"{failed.Count} of {runs.Count} failed - {string.Join("; ", why)}. The other {runs.Count - failed.Count} were done.");
        }
        var c = Get(cursor) ?? throw new GestureException(ErrorCodes.NoCursor, "The cursor was released.");
        return new GestureResult(cursor, $"{seq.Describe} (accessibility)", c.Position, c.Held, runs.Max(t => t.Result.WaitedMs), sw.ElapsedMilliseconds);
    }

    /// <summary>Wait while paused or a person is at the mouse; the waited milliseconds.</summary>
    private async Task<long> WaitForGoAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + _o.QueueTimeout;
        while (true)
        {
            string? why;
            lock (_lock) why = _pauseReason is { } pr ? $"Paused: {pr}." : DateTime.UtcNow < _humanUntil ? "A person is using the mouse or keyboard." : null;
            if (why is null) return sw.ElapsedMilliseconds;
            if (DateTime.UtcNow > deadline) throw new GestureException(ErrorCodes.Paused, $"{why} Waited {(int)_o.QueueTimeout.TotalSeconds} s; nothing was done.");
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Through the accessibility layer: no queue, no turns, no pointer. Pauses still hold it, so the
    /// hotkeys stop it like everything else.
    /// </summary>
    private async Task<GestureResult> RunAccessAsync(int cursor, UiGesture ui, Gesture asked, CancellationToken ct)
    {
        var access = Access ?? throw new GestureException(ErrorCodes.Failed, "this PC has no accessibility layer running, so ui actions are not available.");
        CursorState c;
        lock (_lock)
        {
            if (!_cursors.TryGetValue(cursor, out c!))
                throw new GestureException(ErrorCodes.NoCursor, $"No cursor {cursor}; acquire one first.");
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var waited = await WaitForGoAsync(ct).ConfigureAwait(false);
        Access.UiElement after;
        try
        {
            lock (_lock) { c.Queued++; _acting = c.Id; }
            RaiseChanged();
            after = await access.RunAsync(ui, ct).ConfigureAwait(false);
        }
        catch (ClaudeSkydive.Access.NotAccessibleException ex)
        {
            throw new GestureException(ErrorCodes.Failed, $"Accessibility could not do this: {ex.Message} Nothing was done.");
        }
        finally
        {
            lock (_lock) { if (c.Queued > 0) c.Queued--; if (_acting == c.Id) _acting = null; }
        }
        lock (_lock) c.Position = after.Center ?? c.Position;
        RaiseChanged();
        var what = ReferenceEquals(asked, ui) ? ui.Describe : $"{asked.Describe} as {ui.Describe}";
        return new GestureResult(cursor, $"{what} (accessibility: {after.Describe}{(after.Value is { } v && ui.Action is ClaudeSkydive.Access.UiAction.SetValue or ClaudeSkydive.Access.UiAction.SetRange ? $" now '{(v.Length > 40 ? v[..40] + "..." : v)}'" : "")})",
            c.Position, c.Held, waited, sw.ElapsedMilliseconds - waited);
    }

    /// <summary>
    /// Direct input: no queue, no turns. Hands run at the same time; only pauses (a person at the
    /// mouse, the hotkeys) hold them. Auto falls back to the shared cursor when the target cannot
    /// take direct input.
    /// </summary>
    private async Task<GestureResult> RunDirectAsync(int cursor, Gesture gesture, InputRoute route, CancellationToken ct)
    {
        CursorState c;
        lock (_lock)
        {
            if (!_cursors.TryGetValue(cursor, out c!))
                throw new GestureException(ErrorCodes.NoCursor, $"No cursor {cursor}; acquire one first.");
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var waited = await WaitForGoAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock) { c.Queued++; _acting = c.Id; }
            RaiseChanged();
            await Direct!.RunAsync(cursor, gesture, route == InputRoute.Concurrent, ct).ConfigureAwait(false);
        }
        catch (ClaudeSkydive.Direct.NotDirectException ex)
        {
            if (route != InputRoute.Auto)
                throw new GestureException(ErrorCodes.Failed, $"Direct input could not do this: {ex.Message}");
            lock (_lock) c.Queued--;
            // The window will not take posted input (another user's, elevated, 32-bit...): its
            // accessibility layer often still answers, and still needs no turn.
            if (Access is not null && ClaudeSkydive.Access.AccessInput.Translate(gesture) is { } means)
            {
                try { return await RunAccessAsync(cursor, means, gesture, ct).ConfigureAwait(false); }
                catch (GestureException) { /* not that way either: take a turn on the real pointer */ }
            }
            return await Enqueue(cursor, gesture, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) { if (c.Queued > 0) c.Queued--; if (_acting == c.Id) _acting = null; }
        }
        lock (_lock) c.Position = EndPoint(gesture) ?? c.Position;
        RaiseChanged();
        return new GestureResult(cursor, gesture.Describe + " (direct)", c.Position, c.Held, waited, sw.ElapsedMilliseconds - waited);
    }

    private static PointPx? EndPoint(Gesture g) => g switch
    {
        ClickGesture c => new PointPx(c.X, c.Y),
        PressGesture p => new PointPx(p.X, p.Y),
        ReleaseGesture { X: { } x, Y: { } y } => new PointPx(x, y),
        DragGesture d => new PointPx(d.Path[^1][0], d.Path[^1][1]),
        ScrollGesture s => new PointPx(s.X, s.Y),
        HoverGesture h => new PointPx(h.X, h.Y),
        SequenceGesture q => q.Steps.Select(EndPoint).LastOrDefault(p => p is not null),
        _ => null,
    };

    private async Task<GestureResult> ResolveThenEnqueue(int cursor, Gesture gesture, CancellationToken ct)
    {
        if (_finder is null) throw new GestureException(ErrorCodes.Failed, "this PC has no local sight, so text and image targets are not available.");
        var concrete = await Sight.Targets.ResolveAsync(gesture, _finder, ct).ConfigureAwait(false);
        return await Enqueue(cursor, concrete, ct).ConfigureAwait(false);
    }

    private Gesture ResolveNow(Gesture g)
    {
        if (!Sight.Targets.Has(g)) return g;
        if (_finder is null) throw new GestureException(ErrorCodes.Failed, "this PC has no local sight, so text and image targets are not available.");
        return Sight.Targets.ResolveAsync(g, _finder, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static string StepFailure(int index, Gesture step, string message) =>
        $"Step {index + 1} ({step.Describe}) failed: {message}" + (index > 0 ? $" Steps 1-{index} were done." : " Nothing was done.");

    private Task<GestureResult> Enqueue(int cursor, Gesture gesture, CancellationToken ct)
    {
        WorkItem item;
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Arbiter));
            if (!_cursors.TryGetValue(cursor, out var c))
                throw new GestureException(ErrorCodes.NoCursor, $"No cursor {cursor}; acquire one first.");

            if (!gesture.UsesInput)
            {
                var m = (MoveGesture)gesture;
                c.Position = new PointPx(m.X, m.Y);
                var done = new GestureResult(cursor, gesture.Describe, c.Position, c.Held, 0, 0);
                Monitor.PulseAll(_lock);
                ThreadPool.QueueUserWorkItem(_ => RaiseChanged());
                return Task.FromResult(done);
            }

            item = new WorkItem(cursor, gesture, DateTime.UtcNow + _o.QueueTimeout);
            _queue.AddLast(item);
            c.Queued++;
            Monitor.PulseAll(_lock);
        }

        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                lock (_lock)
                {
                    if (item.Started || !_queue.Remove(item)) return;
                    if (_cursors.TryGetValue(item.Cursor, out var c)) c.Queued--;
                }
                item.Cancel();
            });
        }
        return item.Task;
    }

    private void Validate(Gesture g)
    {
        var screen = _backend.VirtualScreen;
        void Point(int x, int y, string what)
        {
            if (!screen.Contains(new PointPx(x, y)))
                throw new GestureException(ErrorCodes.BadRequest, $"{what} ({x}, {y}) is off the screen {screen}.");
        }
        try
        {
            switch (g)
            {
                case MoveGesture m: Point(m.X, m.Y, "move"); break;
                case UiGesture u:
                    if (u.Element is null && (u.X is null || u.Y is null)) throw new GestureException(ErrorCodes.BadRequest, "a ui action needs element (which control) or x and y.");
                    if (u.Element is null) Point(u.X!.Value, u.Y!.Value, "ui action");
                    if (u.Action is ClaudeSkydive.Access.UiAction.SetValue or ClaudeSkydive.Access.UiAction.SetRange && u.Value is null)
                        throw new GestureException(ErrorCodes.BadRequest, $"{ClaudeSkydive.Access.UiElement.Wire(u.Action)} needs value.");
                    break;
                case ClickGesture c:
                    if (c.Target is null) Point(c.X, c.Y, "click");
                    if (c.Count is < 1 or > 3) throw new GestureException(ErrorCodes.BadRequest, "count must be 1, 2 or 3.");
                    Keys.ParseModifiers(c.Modifiers);
                    break;
                case PressGesture p: Point(p.X, p.Y, "press"); break;
                case ReleaseGesture r:
                    if ((r.X is null) != (r.Y is null)) throw new GestureException(ErrorCodes.BadRequest, "give both x and y, or neither.");
                    if (r.X is { } rx) Point(rx, r.Y!.Value, "release");
                    break;
                case DragGesture d:
                    if (d.Path.Count + (d.From is not null && d.Path.Count == 0 ? 1 : 0) + (d.To is not null && d.Path.Count < 2 ? 1 : 0) < 2)
                        throw new GestureException(ErrorCodes.BadRequest, "a drag needs at least two points (or from/to targets).");
                    if (d.Path.Count > 500) throw new GestureException(ErrorCodes.BadRequest, "a drag can have at most 500 points.");
                    foreach (var pt in d.Path)
                    {
                        if (pt is not { Length: 2 }) throw new GestureException(ErrorCodes.BadRequest, "each drag point is [x, y].");
                        Point(pt[0], pt[1], "drag point");
                    }
                    Keys.ParseModifiers(d.Modifiers);
                    break;
                case ScrollGesture s:
                    if (s.Target is null) Point(s.X, s.Y, "scroll");
                    if (Math.Abs(s.PixelX) > 5000 || Math.Abs(s.PixelY) > 5000) throw new GestureException(ErrorCodes.BadRequest, "scroll at most 5000 pixels at a time.");
                    if (s.Dx == 0 && s.Dy == 0 && s.PixelX == 0 && s.PixelY == 0) throw new GestureException(ErrorCodes.BadRequest, "scroll by at least one notch.");
                    if (Math.Abs(s.Dx) > 50 || Math.Abs(s.Dy) > 50) throw new GestureException(ErrorCodes.BadRequest, "scroll at most 50 notches at a time.");
                    Keys.ParseModifiers(s.Modifiers);
                    break;
                case HoverGesture h:
                    if (h.Target is null) Point(h.X, h.Y, "hover");
                    if (h.DwellMs is < 0 or > 10_000) throw new GestureException(ErrorCodes.BadRequest, "dwell_ms must be 0-10000.");
                    break;
                case TypeGesture t:
                    if (t.Text.Length is 0 or > 10_000) throw new GestureException(ErrorCodes.BadRequest, "text must be 1-10000 characters.");
                    if ((t.FocusX is null) != (t.FocusY is null)) throw new GestureException(ErrorCodes.BadRequest, "give both focus_x and focus_y, or neither.");
                    if (t.FocusX is { } fx) Point(fx, t.FocusY!.Value, "focus");
                    if (t.AsKeys && t.Text.Any(ch => !Keys.TryVirtualKey(ch.ToString(), out _) && ch != ' '))
                        throw new GestureException(ErrorCodes.BadRequest, "as_keys only sends letters, digits, spaces and simple punctuation.");
                    break;
                case KeysGesture k:
                    Keys.Parse(k.Combo);
                    if (k.Repeat is < 1 or > 50) throw new GestureException(ErrorCodes.BadRequest, "repeat must be 1-50.");
                    if ((k.FocusX is null) != (k.FocusY is null)) throw new GestureException(ErrorCodes.BadRequest, "give both focus_x and focus_y, or neither.");
                    if (k.FocusX is { } kx) Point(kx, k.FocusY!.Value, "focus");
                    break;
                case SequenceGesture seq:
                    if (seq.Steps.Count is 0 or > 100) throw new GestureException(ErrorCodes.BadRequest, "a sequence has 1-100 steps.");
                    if (seq.Parallel && seq.Steps.Any(st => st is not UiGesture))
                        throw new GestureException(ErrorCodes.BadRequest, "only ui steps can run all at once (pointer and keyboard steps take turns).");
                    for (var i = 0; i < seq.Steps.Count; i++)
                    {
                        var step = seq.Steps[i];
                        if (step is SequenceGesture or PressGesture or ReleaseGesture or null)
                            throw new GestureException(ErrorCodes.BadRequest,
                                $"step {i + 1}: sequences cannot contain {(step is null ? "nothing" : step.GetType().Name)} (use a drag instead of press/release).");
                        try { Validate(step); }
                        catch (GestureException ex) { throw new GestureException(ex.Code, $"step {i + 1}: {ex.Message}"); }
                    }
                    if (seq.Steps.OfType<WaitGesture>().Sum(w => w.Ms) > 10_000)
                        throw new GestureException(ErrorCodes.BadRequest, "a sequence may wait at most 10000 ms in total.");
                    break;
                case WaitGesture w:
                    if (w.Ms is < 0 or > 5_000) throw new GestureException(ErrorCodes.BadRequest, "a wait is 0-5000 ms.");
                    break;
                default:
                    throw new GestureException(ErrorCodes.BadRequest, $"unknown gesture {g.GetType().Name}.");
            }
        }
        catch (FormatException ex)
        {
            throw new GestureException(ErrorCodes.BadRequest, ex.Message);
        }
    }

    // ------------------------------------------------------------------ the worker

    private void WorkerLoop()
    {
        while (true)
        {
            WorkItem? item = null;
            int? forceRelease = null;
            lock (_lock)
            {
                while (true)
                {
                    if (_disposed)
                    {
                        foreach (var w in _queue) w.Fail(new GestureException(ErrorCodes.Internal, "The daemon is shutting down."));
                        _queue.Clear();
                        return;
                    }
                    var now = DateTime.UtcNow;
                    ExpireQueued(now);
                    if (_grabHolder is { } holder && now - _grabActivity > _o.GrabTimeout)
                    {
                        forceRelease = holder;
                        break;
                    }
                    item = NextRunnable(now);
                    if (item is not null) break;
                    Monitor.Wait(_lock, 50);
                }
                if (item is not null)
                {
                    _queue.Remove(item);
                    item.Started = true;
                    _acting = item.Cursor;
                    if (_cursors.TryGetValue(item.Cursor, out var c) && !item.ReleaseAll) c.Queued--;
                }
            }

            if (forceRelease is { } f)
            {
                try { ReleaseAllButtons(f); } catch { /* the device may be gone; nothing else to do */ }
                continue;
            }

            RaiseChanged();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = Execute(item!);
                Sleep(_o.SettleMs);
                item!.Succeed(result with { RanMs = sw.ElapsedMilliseconds });
            }
            catch (GestureException ex) { item!.Fail(ex); }
            catch (Exception ex) { item!.Fail(new GestureException(ErrorCodes.Internal, ex.Message)); }
            finally
            {
                lock (_lock) _acting = null;
                RaiseChanged();
            }
        }
    }

    private WorkItem? NextRunnable(DateTime now)
    {
        // Letting go of buttons is always allowed: it can only make things safer.
        var release = _queue.FirstOrDefault(w => w.ReleaseAll);
        if (release is not null) return release;
        // A person's gestures go first, and are not held back by pauses (they are the person).
        var person = _queue.FirstOrDefault(w => _cursors.TryGetValue(w.Cursor, out var pc) && pc.Person && (_grabHolder is null || _grabHolder == w.Cursor));
        if (person is not null) return person;
        if (_pauseReason is not null || now < _humanUntil) return null;
        return _grabHolder is { } holder ? _queue.FirstOrDefault(w => w.Cursor == holder) : _queue.First?.Value;
    }

    private void ExpireQueued(DateTime now)
    {
        foreach (var w in _queue.Where(w => now > w.Deadline).ToList())
        {
            _queue.Remove(w);
            if (_cursors.TryGetValue(w.Cursor, out var c)) c.Queued--;
            var why = _pauseReason is not null ? (ErrorCodes.Paused, $"Paused: {_pauseReason}.")
                : now < _humanUntil ? (ErrorCodes.Paused, "A person is using the mouse or keyboard.")
                : _grabHolder is { } h && _cursors.TryGetValue(h, out var holder) ? (ErrorCodes.Busy, $"Cursor '{holder.Name}' is holding a mouse button.")
                : (ErrorCodes.Busy, "Other cursors kept the input busy.");
            w.Fail(new GestureException(why.Item1, $"{why.Item2} Waited {(int)_o.QueueTimeout.TotalSeconds} s; nothing was done."));
        }
    }

    private GestureResult Execute(WorkItem item)
    {
        CursorState c;
        lock (_lock)
        {
            if (!_cursors.TryGetValue(item.Cursor, out c!))
                throw new GestureException(ErrorCodes.NoCursor, "The cursor was released.");
        }
        var waited = (long)(DateTime.UtcNow - item.Enqueued).TotalMilliseconds;
        if (item.ReleaseAll)
        {
            ReleaseAllButtons(item.Cursor);
            return new GestureResult(c.Id, "release all", c.Position, c.Held, waited, 0);
        }

        var g = item.Gesture!;
        if (g is SequenceGesture seq)
        {
            for (var i = 0; i < seq.Steps.Count; i++)
            {
                try
                {
                    if (i > 0) Sleep(_o.SettleMs);
                    RunOne(c, ResolveNow(seq.Steps[i]));
                }
                catch (GestureException ex) { throw new GestureException(ex.Code, StepFailure(i, seq.Steps[i], ex.Message)); }
                catch (Exception ex) when (ex is not GestureException) { throw new GestureException(ErrorCodes.Internal, StepFailure(i, seq.Steps[i], ex.Message)); }
            }
        }
        else RunOne(c, g);
        lock (_lock) { if (_grabHolder == c.Id) _grabActivity = DateTime.UtcNow; }
        return new GestureResult(c.Id, g.Describe, c.Position, c.Held, waited, 0);
    }

    private void RunOne(CursorState c, Gesture g)
    {
        switch (g)
        {
            case ClickGesture click: Click(c, click); break;
            case PressGesture press: Press(c, press); break;
            case ReleaseGesture rel: ReleaseButton(c, rel); break;
            case DragGesture drag: Drag(c, drag); break;
            case ScrollGesture { PixelX: not 0 } or ScrollGesture { PixelY: not 0 }:
                ScrollPixels(c, (ScrollGesture)g);
                break;
            case ScrollGesture scroll:
                WithModifiers(scroll.Modifiers, () =>
                {
                    MoveVerified(c, new PointPx(scroll.X, scroll.Y));
                    _backend.Wheel(c.Id, c.Position, scroll.Dy, scroll.Dx);
                });
                break;
            case HoverGesture hover:
                MoveVerified(c, new PointPx(hover.X, hover.Y));
                Sleep(hover.DwellMs);
                break;
            case MoveGesture move:
                c.Position = new PointPx(move.X, move.Y);
                break;
            case WaitGesture wait:
                Sleep(wait.Ms);
                break;
            case TypeGesture type:
                if (type.FocusX is { } fx) ClickOnce(c, new PointPx(fx, type.FocusY!.Value), MouseButton.Left);
                if (type.AsKeys) TypeAsKeys(type.Text);
                else _backend.Text(type.Text);
                break;
            case KeysGesture keys:
                if (keys.FocusX is { } kx) ClickOnce(c, new PointPx(kx, keys.FocusY!.Value), MouseButton.Left);
                var combo = Keys.Parse(keys.Combo);
                for (var i = 0; i < keys.Repeat; i++) PressCombo(combo);
                break;
            default:
                throw new GestureException(ErrorCodes.BadRequest, $"{g.Describe} cannot run here.");
        }
    }

    /// <summary>Where the real pointer is now (the person's mouse, unless a hand is using it).</summary>
    public PointPx RealPointer => _backend.GetPointer();

    // ------------------------------------------------------------------ primitives

    private void MoveVerified(CursorState c, PointPx to)
    {
        _backend.MovePointer(c.Id, to);
        var actual = _backend.GetPointer();
        c.Position = actual;
        if (actual.DistanceTo(to) > _o.PointerTolerancePx)
            throw new GestureException(ErrorCodes.Failed,
                $"The pointer went to {actual}, not {to}, so nothing was pressed. Another program or a person may be moving the mouse, " +
                "or the point is on a screen the pointer cannot reach.");
        c.Position = to;
    }

    private void ScrollPixels(CursorState c, ScrollGesture s)
    {
        const int PerNotch = 100;
        var at = new PointPx(s.X, s.Y);
        if (_backend is IPixelWheel smooth)
        {
            if (!smooth.ScrollsAtPoint) MoveVerified(c, at);
            smooth.WheelPixels(c.Id, at, s.PixelY, s.PixelX);
            return;
        }
        // Whole notches only: save up until there is one.
        c.WheelY += s.PixelY; c.WheelX += s.PixelX;
        int dy = c.WheelY / PerNotch, dx = c.WheelX / PerNotch;
        if (dy == 0 && dx == 0) return;
        c.WheelY -= dy * PerNotch; c.WheelX -= dx * PerNotch;
        MoveVerified(c, at);
        _backend.Wheel(c.Id, c.Position, dy, dx);
    }

    private void Click(CursorState c, ClickGesture click) =>
        WithModifiers(click.Modifiers, () =>
        {
            MoveVerified(c, new PointPx(click.X, click.Y));
            for (var i = 0; i < click.Count; i++)
            {
                if (i > 0) Sleep(_o.MultiClickGapMs);
                PressAndRelease(c, click.Button);
            }
        });

    private void ClickOnce(CursorState c, PointPx at, MouseButton button)
    {
        MoveVerified(c, at);
        PressAndRelease(c, button);
        Sleep(_o.SettleMs);
    }

    private void PressAndRelease(CursorState c, MouseButton button)
    {
        var flag = button.ToFlag();
        _backend.SetButtons(c.Id, c.Position, c.Held | flag);
        try { Sleep(_o.ClickHoldMs); }
        finally { _backend.SetButtons(c.Id, c.Position, c.Held & ~flag); }
    }

    private void Press(CursorState c, PressGesture press)
    {
        if (c.Held.HasFlag(press.Button.ToFlag()))
            throw new GestureException(ErrorCodes.BadRequest, $"{press.Button} is already held by this cursor.");
        MoveVerified(c, new PointPx(press.X, press.Y));
        var held = c.Held | press.Button.ToFlag();
        _backend.SetButtons(c.Id, c.Position, held);
        lock (_lock)
        {
            c.Held = held;
            _grabHolder = c.Id;
            _grabActivity = DateTime.UtcNow;
        }
    }

    private void ReleaseButton(CursorState c, ReleaseGesture rel)
    {
        var flag = rel.Button.ToFlag();
        if (!c.Held.HasFlag(flag))
            throw new GestureException(ErrorCodes.BadRequest, $"{rel.Button} is not held by this cursor.");
        GestureException? moveProblem = null;
        if (rel.X is { } x)
        {
            try { MoveVerified(c, new PointPx(x, rel.Y!.Value)); }
            catch (GestureException ex) { moveProblem = ex; }
        }
        var held = c.Held & ~flag;
        // Release whatever happened with the move: a button must never be left down.
        _backend.SetButtons(c.Id, c.Position, held);
        lock (_lock)
        {
            c.Held = held;
            if (held == Buttons.None && _grabHolder == c.Id) _grabHolder = null;
        }
        if (moveProblem is not null)
            throw new GestureException(ErrorCodes.Failed, "The button was released, but not where asked: " + moveProblem.Message);
    }

    private void Drag(CursorState c, DragGesture drag) =>
        WithModifiers(drag.Modifiers, () =>
        {
            var points = drag.Path.Select(p => new PointPx(p[0], p[1])).ToList();
            var flag = drag.Button.ToFlag();
            MoveVerified(c, points[0]);
            _backend.SetButtons(c.Id, c.Position, c.Held | flag);
            try
            {
                Sleep(_o.ClickHoldMs);
                for (var i = 1; i < points.Count; i++)
                {
                    var from = points[i - 1];
                    var to = points[i];
                    var steps = Math.Clamp(from.DistanceTo(to) / Math.Max(1, _o.DragStepPx), 1, Math.Max(1, _o.DragMaxSteps));
                    for (var s = 1; s <= steps; s++)
                    {
                        var p = new PointPx(from.X + (to.X - from.X) * s / steps, from.Y + (to.Y - from.Y) * s / steps);
                        _backend.MovePointer(c.Id, p);
                        c.Position = p;
                        Sleep(_o.DragStepMs);
                    }
                }
                var end = _backend.GetPointer();
                if (end.DistanceTo(points[^1]) > _o.PointerTolerancePx)
                {
                    _backend.SetButtons(c.Id, end, c.Held & ~flag);
                    c.Position = end;
                    throw new GestureException(ErrorCodes.Failed,
                        $"The drag ended at {end}, not {points[^1]}; the button was released there. Check the result before continuing.");
                }
                Sleep(_o.ClickHoldMs);
            }
            finally
            {
                _backend.SetButtons(c.Id, c.Position, c.Held & ~flag);
            }
        });

    private void ReleaseAllButtons(int cursor)
    {
        CursorState? c;
        lock (_lock) _cursors.TryGetValue(cursor, out c);
        if (c is null) return;
        _backend.SetButtons(c.Id, c.Position, Buttons.None);
        lock (_lock)
        {
            c.Held = Buttons.None;
            if (_grabHolder == cursor) _grabHolder = null;
        }
        RaiseChanged();
    }

    private void WithModifiers(List<string>? names, Action action)
    {
        var mods = Keys.ParseModifiers(names);
        var down = new List<ushort>();
        try
        {
            foreach (var m in mods) { _backend.Key(m, true); down.Add(m); }
            action();
        }
        finally
        {
            for (var i = down.Count - 1; i >= 0; i--) _backend.Key(down[i], false);
        }
    }

    private void PressCombo(KeyCombo combo)
    {
        var down = new List<ushort>();
        try
        {
            foreach (var m in combo.Modifiers) { _backend.Key(m, true); down.Add(m); }
            _backend.Key(combo.Key, true);
            _backend.Key(combo.Key, false);
        }
        finally
        {
            for (var i = down.Count - 1; i >= 0; i--) _backend.Key(down[i], false);
        }
    }

    private void TypeAsKeys(string text)
    {
        foreach (var ch in text)
        {
            if (ch == ' ') { PressCombo(new KeyCombo(Array.Empty<ushort>(), 0x20)); continue; }
            Keys.TryVirtualKey(ch.ToString(), out var vk);
            var shifted = char.IsUpper(ch) ? new ushort[] { Keys.Shift } : Array.Empty<ushort>();
            PressCombo(new KeyCombo(shifted, vk));
        }
    }

    /// <summary>Every deliberate pause goes through here; tests can observe them instead of timing wall clocks.</summary>
    internal Action<int> SleepHook { get; set; } = Thread.Sleep;

    private void Sleep(int ms)
    {
        if (ms > 0) SleepHook(ms);
    }

    // ------------------------------------------------------------------ plumbing

    private CursorInfo Info(CursorState c) =>
        new(c.Id, c.Name, c.Color, c.Position, c.Held, c.Queued, _acting == c.Id);

    private void RaiseChanged()
    {
        var handler = CursorsChanged;
        if (handler is null) return;
        IReadOnlyList<CursorInfo> snapshot;
        try { snapshot = List(); } catch (ObjectDisposedException) { return; }
        try { handler(snapshot); } catch { /* a display problem must never stop input */ }
    }

    public void Dispose()
    {
        int[] ids;
        lock (_lock) ids = _cursors.Keys.ToArray();
        foreach (var id in ids)
        {
            try { Release(id); } catch { /* best effort on shutdown */ }
        }
        lock (_lock)
        {
            _disposed = true;
            Monitor.PulseAll(_lock);
        }
        _worker.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class CursorState
    {
        public CursorState(int id, string name, string color, PointPx position)
        {
            Id = id; Name = name; Color = color; Position = position;
        }
        public int Id { get; }
        public string Name { get; }
        public string Color { get; }
        public PointPx Position { get; set; }
        public Buttons Held { get; set; }
        public int Queued { get; set; }
        public bool Person { get; set; }
        /// <summary>Pixels scrolled but not yet a whole notch.</summary>
        public int WheelX, WheelY;
    }

    private sealed class WorkItem
    {
        private readonly TaskCompletionSource<GestureResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WorkItem(int cursor, Gesture? gesture, DateTime deadline)
        {
            Cursor = cursor; Gesture = gesture; Deadline = deadline; Enqueued = DateTime.UtcNow;
        }
        public int Cursor { get; }
        public Gesture? Gesture { get; }
        public DateTime Deadline { get; }
        public DateTime Enqueued { get; }
        public bool ReleaseAll { get; init; }
        public bool Started { get; set; }
        public Task<GestureResult> Task => _tcs.Task;
        public void Succeed(GestureResult r) => _tcs.TrySetResult(r);
        public void Fail(Exception e) => _tcs.TrySetException(e);
        public void Cancel() => _tcs.TrySetCanceled();
    }
}
