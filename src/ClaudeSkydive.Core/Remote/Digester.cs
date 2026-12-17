using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Remote;

/// <summary>
/// Describes screen changes in words while the brains are still thinking: once a change settles,
/// its close-ups go to the describe model and the answer becomes a "digest" event. A look that finds
/// a digest covering everything that changed can skip the image. Paces itself to leave most of the
/// per-minute budget for finding and checking.
/// </summary>
public sealed class Digester : IDisposable
{
    private readonly PerceptionHub _eyes;
    private readonly RemoteVision _remote;
    private readonly Func<ClipPlan, string, int, ClipImage> _render;
    private readonly Func<List<RectPx>> _monitors;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private DateTime _coveredUntil = DateTime.MinValue;
    private DateTime _lastRun = DateTime.MinValue;

    public TimeSpan SettleFor { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan MinGap { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Requests left this minute below which digests wait (the rest are for locate / check / read).</summary>
    public int KeepBudget { get; init; } = 12;
    public int BudgetTokens { get; init; } = 1500;

    public Digester(PerceptionHub eyes, RemoteVision remote, Func<ClipPlan, string, int, ClipImage> render, Func<List<RectPx>> monitors, bool start = true)
    {
        _eyes = eyes; _remote = remote; _render = render; _monitors = monitors;
        _loop = start ? Task.Run(Loop) : Task.CompletedTask;
    }

    /// <summary>Everything that changed up to this moment has been described (the start of the last digest).</summary>
    public DateTime CoveredUntil { get { lock (this) return _coveredUntil; } }
    public string? LastDigest { get; private set; }
    public string? LastError { get; private set; }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(200, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { await StepAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { LastError = ex.Message; await Task.Delay(2000).ConfigureAwait(false); }
        }
    }

    /// <summary>One round: digest the settled changes since the last digest, if any (public for tests).</summary>
    public async Task<bool> StepAsync(CancellationToken ct)
    {
        if (!_remote.CanSee) return false;
        var now = DateTime.UtcNow;
        if (now - _lastRun < MinGap || _remote.Client.Budget <= KeepBudget) return false;
        var monitor = _monitors().FirstOrDefault();
        if (monitor.Width <= 0) return false;
        var since = CoveredUntil == DateTime.MinValue ? now - TimeSpan.FromSeconds(5) : CoveredUntil;
        var changed = _eyes.Changes.ChangedSince(since, monitor);
        if (changed.Count == 0) return false;
        if (now - _eyes.Changes.LastChangeIn(monitor) < SettleFor) return false; // still moving: wait for it to settle

        _lastRun = now;
        var start = now;
        var events = _eyes.EventsAfter(Math.Max(0, _eyes.LatestSeq - 20)).Where(e => e.Kind != PerceptionEvent.Digest && e.At >= since).ToList();
        var priority = events.Where(e => e.Ui?.Bounds is not null).Select(e => e.Ui!.Bounds!.Value).ToList();
        var plan = ClipPlanner.Plan(monitor, changed, priority, BudgetTokens);
        var image = await Task.Run(() => _render(plan, "jpeg", 80), ct).ConfigureAwait(false);
        var text = await _remote.DescribeAsync(image.Data, image.MimeType, plan, events, ct).ConfigureAwait(false);
        LastDigest = text;
        LastError = null;
        lock (this) _coveredUntil = start;
        _eyes.Add(PerceptionEvent.Digest, text, changed.ToArray());
        return true;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }
}
