namespace ClaudeSkydive.Perception;

/// <summary>
/// The local "eyes": every frame and every UI event lands here. Keeps the event log, recent frames,
/// per-area change times, and wakes anyone waiting for a condition the moment it holds.
/// </summary>
public sealed class PerceptionHub
{
    public const int MaxEvents = 4000;
    public const int MaxFrames = 48;

    private readonly object _gate = new();
    private readonly LinkedList<PerceptionEvent> _events = new();
    private readonly LinkedList<Frame> _frames = new();
    private readonly List<Waiter> _waiters = new();
    private long _seq;

    public ChangeTracker Changes { get; }
    /// <summary>Local sight, for "seen" conditions (text or an image on screen).</summary>
    public ClaudeSkydive.Sight.Finder? Finder { get; set; }
    /// <summary>The apps' accessibility layer, for control conditions.</summary>
    public ClaudeSkydive.Access.IAccessibility? Access { get; set; }
    /// <summary>Areas never counted as changes (agents' own cursor markers).</summary>
    public Func<RectPx, bool>? Ignore { get; set; }
    public DateTime LastFrameAt { get; private set; } = DateTime.MinValue;
    public event Action<PerceptionEvent>? EventAdded;

    public PerceptionHub(ChangeTracker? tracker = null) => Changes = tracker ?? new ChangeTracker();

    public long LatestSeq { get { lock (_gate) return _seq; } }

    // ------------------------------------------------------------------ sleeping

    /// <summary>How long the eyes stay open after someone last used them; null (default) = always open.</summary>
    public TimeSpan? SleepAfter { get; set; }
    private DateTime _wantedAt = DateTime.MinValue;
    private volatile bool _asleep;

    /// <summary>No frames are coming in: what did not change since the last one is not known.</summary>
    public bool Asleep => _asleep;

    /// <summary>Should the grabber take frames now? Only while someone uses or waits on them, when the eyes may sleep.</summary>
    public bool Wanted { get { lock (_gate) return SleepAfter is not { } after || _waiters.Count > 0 || DateTime.UtcNow - _wantedAt < after; } }

    /// <summary>The grabber stopped taking frames.</summary>
    public void FellAsleep() => _asleep = true;

    /// <summary>Someone is about to use the eyes: open them, and give the first frame a moment to arrive.</summary>
    public async Task WakeAsync(CancellationToken ct = default)
    {
        if (SleepAfter is null) return;
        lock (_gate) _wantedAt = DateTime.UtcNow;
        for (var i = 0; _asleep && i < 50; i++) await Task.Delay(20, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ input

    public void AddFrame(Frame frame)
    {
        var regions = Changes.Ingest(frame, Ignore);
        PerceptionEvent? screen = null;
        lock (_gate)
        {
            LastFrameAt = frame.At;
            if (regions.Count > 0)
            {
                // Keep recent frames only when something happened: a still screen costs nothing.
                _frames.AddLast(frame);
                while (_frames.Count > MaxFrames) _frames.RemoveFirst();
                screen = Coalesce(frame.At, regions);
            }
        }
        _asleep = false;
        if (screen is not null) EventAdded?.Invoke(screen);
        CheckWaiters();
    }

    public PerceptionEvent Add(string kind, string text, IReadOnlyList<RectPx>? regions = null, UiInfo? ui = null, int? cursor = null, DateTime? at = null)
    {
        PerceptionEvent e;
        lock (_gate)
        {
            e = new PerceptionEvent(++_seq, at ?? DateTime.UtcNow, kind, text, regions, ui, cursor);
            Append(e);
        }
        EventAdded?.Invoke(e);
        CheckWaiters();
        return e;
    }

    /// <summary>Screen changes within 300 ms of the previous screen event extend it, so a redraw is one event, not twenty.</summary>
    private PerceptionEvent? Coalesce(DateTime at, IReadOnlyList<RectPx> regions)
    {
        if (_events.Last?.Value is { Kind: PerceptionEvent.Screen } prev && at - prev.At < TimeSpan.FromMilliseconds(300))
        {
            var merged = (prev.Regions ?? Array.Empty<RectPx>()).Concat(regions).ToList();
            var bounded = merged.Count > 12 ? new List<RectPx> { Union(merged) } : merged;
            _events.RemoveLast();
            var updated = prev with { At = at, Regions = bounded, Text = ScreenText(bounded) };
            Append(updated);
            return null;
        }
        var e = new PerceptionEvent(++_seq, at, PerceptionEvent.Screen, ScreenText(regions), regions);
        Append(e);
        return e;
    }

    private static string ScreenText(IReadOnlyList<RectPx> r) =>
        r.Count == 1 ? $"screen changed at {r[0]}" : $"screen changed in {r.Count} areas, around {Union(r)}";

    private void Append(PerceptionEvent e)
    {
        _events.AddLast(e);
        while (_events.Count > MaxEvents) _events.RemoveFirst();
    }

    public static RectPx Union(IEnumerable<RectPx> rects)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var r in rects) { x0 = Math.Min(x0, r.X); y0 = Math.Min(y0, r.Y); x1 = Math.Max(x1, r.Right); y1 = Math.Max(y1, r.Bottom); }
        return x0 == int.MaxValue ? default : new RectPx(x0, y0, x1 - x0, y1 - y0);
    }

    // ------------------------------------------------------------------ queries

    public IReadOnlyList<PerceptionEvent> EventsAfter(long seq, int max = 200)
    {
        lock (_gate) return _events.Where(e => e.Seq > seq).TakeLast(max).ToList();
    }

    /// <summary>Recent frames at or after a time (oldest first), for key frames.</summary>
    public IReadOnlyList<Frame> FramesSince(DateTime since)
    {
        lock (_gate) return _frames.Where(f => f.At >= since).ToList();
    }

    public bool Holds(WatchCondition c, DateTime since, long sinceSeq, DateTime now) => c switch
    {
        ChangedCondition ch => Changes.LastChangeIn(Region(ch.Region)) > since,
        StableCondition st => now - Max(since, Changes.LastChangeIn(Region(st.Region))) >= TimeSpan.FromMilliseconds(st.Ms)
                              && LastFrameAt >= now - TimeSpan.FromMilliseconds(Math.Max(500, st.Ms)),
        UiCondition ui => EventsAfter(sinceSeq, MaxEvents).Any(ui.Matches),
        SaidCondition said => EventsAfter(sinceSeq, MaxEvents).Any(said.Matches),
        SeenCondition or ControlCondition or LooksCondition => false, // answered by the waiter's own looking loop
        _ => false,
    };

    private RectPx Region(int[]? r) =>
        r is { Length: 4 } ? new RectPx(r[0], r[1], r[2], r[3]) : (Changes.Last?.Source ?? new RectPx(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue));

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    // ------------------------------------------------------------------ waiting

    public sealed record WaitResult(bool Met, int? Index, string Description, long ElapsedMs, long SinceSeq, DateTime Since);

    /// <summary>Wait until any of the conditions holds (checked on every frame and event), or the timeout.</summary>
    public Task<WaitResult> WaitAsync(IReadOnlyList<WatchCondition> any, TimeSpan timeout, CancellationToken ct = default) =>
        WaitAsync(any, timeout, DateTime.UtcNow, LatestSeq, ct);

    /// <summary>
    /// The same, counting only what happened after <paramref name="since"/> / <paramref name="sinceSeq"/>. Take
    /// both just before acting, so a dialog that opens while the click is still being made is not missed.
    /// </summary>
    public async Task<WaitResult> WaitAsync(IReadOnlyList<WatchCondition> any, TimeSpan timeout, DateTime since, long sinceSeq, CancellationToken ct = default)
    {
        var w = new Waiter(any, since, sinceSeq);
        lock (_gate) _waiters.Add(w);
        CheckWaiters();
        // Text and images are read locally: look again whenever the area changed (at most every 100 ms).
        // Controls are asked of the app every 100 ms, changed pixels or not.
        var seen = any.Select((c, i) => (c, i)).Where(x => x.c is SeenCondition or ControlCondition or LooksCondition).ToList();
        using var looking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (seen.Count > 0)
        {
            if (Finder is null && seen.Any(x => x.c is SeenCondition)) throw new GestureException(ErrorCodes.Failed, "this PC has no local sight, so text and image conditions are not available.");
            if (seen.Any(x => x.c is LooksCondition) && Finder?.Remote is not { CanSee: true })
                throw new GestureException(ErrorCodes.Failed, "looks conditions need the NVIDIA layer (a key and share_screen in nvidia.json).");
            if (Access is null && seen.Any(x => x.c is ControlCondition)) throw new GestureException(ErrorCodes.Failed, "the accessibility layer is not running, so control conditions are not available.");
            _ = Task.Run(async () =>
            {
                var checkedAt = new Dictionary<int, DateTime>();
                while (!looking.IsCancellationRequested && !w.Done.Task.IsCompleted)
                {
                    foreach (var (c, i) in seen)
                    {
                        if (c is LooksCondition lc)
                        {
                            var area = lc.Region is { Length: 4 } lr ? new RectPx(lr[0], lr[1], lr[2], lr[3]) : (Changes.Last?.Source ?? default);
                            var asked = checkedAt.TryGetValue(i, out var at) ? at : DateTime.MinValue;
                            if (asked != DateTime.MinValue && (DateTime.UtcNow - asked < TimeSpan.FromMilliseconds(1500) || area.Width > 0 && Changes.LastChangeIn(area) <= asked)) continue;
                            checkedAt[i] = DateTime.UtcNow;
                            try
                            {
                                if (await Finder!.LooksAsync(lc, looking.Token).ConfigureAwait(false) == true) { w.Done.TrySetResult(i); break; }
                            }
                            catch (OperationCanceledException) { return; }
                            catch (GestureException ex) { w.Done.TrySetException(ex); return; }
                            continue;
                        }
                        if (c is ControlCondition cc)
                        {
                            try
                            {
                                var within = cc.Region is { Length: 4 } cr ? new RectPx(cr[0], cr[1], cr[2], cr[3]) : (RectPx?)null;
                                var found = await Access!.FindAllAsync(cc.Element, within, 50, looking.Token).ConfigureAwait(false);
                                var holds = cc.Present ? found.Any(cc.StateHolds) : found.Count == 0;
                                if (holds) { w.Done.TrySetResult(i); break; }
                            }
                            catch (OperationCanceledException) { return; }
                            catch (ClaudeSkydive.Access.NotAccessibleException) { /* the control flickered; ask again next time */ }
                            catch (GestureException ex) { w.Done.TrySetException(ex); return; }
                            continue;
                        }
                        var sc = (SeenCondition)c;
                        var region = sc.Target.Region is { Length: 4 } r ? new RectPx(r[0], r[1], r[2], r[3]) : (Changes.Last?.Source ?? default);
                        var last = checkedAt.TryGetValue(i, out var t) ? t : DateTime.MinValue;
                        if (last != DateTime.MinValue && region.Width > 0 && Changes.LastChangeIn(region) <= last) continue;
                        checkedAt[i] = DateTime.UtcNow;
                        try
                        {
                            var hits = await Finder!.FindAllAsync(sc.Target, looking.Token).ConfigureAwait(false);
                            if ((hits.Count >= sc.Target.Occurrence) == sc.Present) { w.Done.TrySetResult(i); break; }
                        }
                        catch (OperationCanceledException) { return; }
                        catch (GestureException ex) { w.Done.TrySetException(ex); return; }
                    }
                    try { await Task.Delay(100, looking.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }, looking.Token);
        }
        using var reg = ct.Register(() => w.Done.TrySetCanceled());
        var finished = await Task.WhenAny(w.Done.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        lock (_gate) _waiters.Remove(w);
        looking.Cancel();
        var elapsed = (long)(DateTime.UtcNow - w.Since).TotalMilliseconds;
        if (finished == w.Done.Task)
        {
            var i = await w.Done.Task.ConfigureAwait(false);
            return new WaitResult(true, i, any[i].Describe, elapsed, w.SinceSeq, w.Since);
        }
        ct.ThrowIfCancellationRequested();
        return new WaitResult(false, null, "timed out", elapsed, w.SinceSeq, w.Since);
    }

    /// <summary>Re-checks stability-based waits on a timer: stillness is the absence of events, so nothing else triggers it.</summary>
    public void Tick() => CheckWaiters();

    private void CheckWaiters()
    {
        List<Waiter> current;
        lock (_gate) current = _waiters.ToList();
        var now = DateTime.UtcNow;
        foreach (var w in current)
            for (var i = 0; i < w.Conditions.Count; i++)
                if (Holds(w.Conditions[i], w.Since, w.SinceSeq, now)) { w.Done.TrySetResult(i); break; }
    }

    private sealed class Waiter
    {
        public Waiter(IReadOnlyList<WatchCondition> c, DateTime since, long seq) { Conditions = c; Since = since; SinceSeq = seq; }
        public IReadOnlyList<WatchCondition> Conditions { get; }
        public DateTime Since { get; }
        public long SinceSeq { get; }
        public TaskCompletionSource<int> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
