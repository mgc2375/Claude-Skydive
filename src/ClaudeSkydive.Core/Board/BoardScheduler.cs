using System.Diagnostics;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Board;

/// <summary>
/// The to-do board. Brains post jobs; the scheduler decides each one with the decision model, and
/// hands the chosen action to a free hand, running as many jobs at once as there are hands. Jobs
/// wait for the jobs they come after, and jobs sharing a lane run one at a time.
/// </summary>
public sealed class BoardScheduler : IDisposable
{
    private readonly Arbiter _arbiter;
    private readonly PerceptionHub _eyes;
    private readonly IDecider _decider;
    private readonly DecisionPolicy _policy;
    private readonly Func<string?> _context;
    private readonly object _gate = new();
    private readonly List<Entry> _jobs = new();
    private readonly Queue<int> _freeHands;
    private readonly HashSet<string> _busyLanes = new();
    /// <summary>When each brain last got a hand (a dispatch counter): between equals, the one served longest ago goes next.</summary>
    private readonly Dictionary<string, long> _lastServed = new();
    private long _serveSeq;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private long _resultSeq;
    private int _nextId;

    /// <summary>Raised for every state change (from any thread).</summary>
    public event Action<JobStatus>? Changed;
    /// <summary>Raised for every decision the model makes for a job, with what it was asked (the learning log).</summary>
    public event Action<string, DecisionRequest, Decision>? Decided;
    /// <summary>Saved routines; null = routines are not available.</summary>
    public RoutineStore? Routines { get; set; }

    /// <summary>Brains working as a team: jobs may not touch an area another brain has.</summary>
    public TeamBoard? Team { get; set; }

    public BoardScheduler(Arbiter arbiter, PerceptionHub eyes, IReadOnlyList<int> hands, IDecider decider,
        DecisionPolicy? policy = null, Func<string?>? context = null)
    {
        if (hands.Count == 0) throw new ArgumentException("At least one hand is needed.");
        _arbiter = arbiter;
        _eyes = eyes;
        _decider = decider;
        _policy = policy ?? new DecisionPolicy();
        _context = context ?? (() => null);
        _freeHands = new Queue<int>(hands);
        Hands = hands;
        _loop = Task.Run(Loop);
    }

    public IReadOnlyList<int> Hands { get; }
    public string DeciderName => _decider.Name;

    // ------------------------------------------------------------------ brain-facing

    /// <summary>Validate and queue jobs; returns their ids. Nothing is queued if any job is invalid.</summary>
    public IReadOnlyList<string> Post(IReadOnlyList<JobSpec> jobs)
    {
        var errors = new List<string>();
        lock (_gate)
        {
            var known = _jobs.Select(j => j.Status.Id).ToHashSet();
            var batch = new HashSet<string>();
            foreach (var (job, i) in jobs.Select((j, i) => (j, i)))
            {
                job.Id = string.IsNullOrWhiteSpace(job.Id) ? $"j{Interlocked.Increment(ref _nextId)}" : job.Id.Trim();
                var where = $"job {i + 1} ({job.Id})";
                if (known.Contains(job.Id) || !batch.Add(job.Id)) errors.Add($"{where}: the id is already used.");
                if (string.IsNullOrWhiteSpace(job.Judgment)) errors.Add($"{where}: judgment is required - say what you concluded and want done.");
                if (job.Options.Count == 0) errors.Add($"{where}: give at least one option.");
                foreach (var o in job.Options)
                {
                    if (string.IsNullOrWhiteSpace(o.Name) || o.Name.Equals(Jobs.None, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"{where}: every option needs a name other than '{Jobs.None}' (do-nothing is added for you).");
                    var kinds = (o.Do is null ? 0 : 1) + (o.Run is null ? 0 : 1) + (o.Routine is null ? 0 : 1);
                    if (kinds != 1) errors.Add($"{where}: option '{o.Name}' needs exactly one of do (a gesture), run (a playbook) or routine.");
                    if (o.SaveAs is not null && o.Run is null) errors.Add($"{where}: option '{o.Name}': save_as only saves a playbook (run).");
                    Playbook? check = o.Run;
                    try
                    {
                        if (o.Routine is not null)
                            check = (Routines ?? throw new GestureException(ErrorCodes.BadRequest, "routines are not available.")).Expand(o.Routine, o.Args);
                        else if (o.Run is not null && o.Args is not null) check = RoutineStore.Fill(o.Run, o.Args);
                    }
                    catch (GestureException ex) { errors.Add($"{where}: option '{o.Name}': {ex.Message}"); check = null; }
                    if (check is not null)
                        foreach (var problem in PlaybookCheck.Problems(check)) errors.Add($"{where}: option '{o.Name}': {problem}");
                }
                if (job.Options.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != job.Options.Count)
                    errors.Add($"{where}: option names must be distinct.");
                if (job.Direct && (job.Options.Count != 1 || job.Options[0].Destructive))
                    errors.Add($"{where}: direct jobs have exactly one option and it cannot be destructive.");
                if (Team is not null && job.Brain is not null && Team.Admit(job, job.Brain) is { } clash)
                    errors.Add($"{where}: {clash}");
                foreach (var dep in job.After ?? new())
                    if (!known.Contains(dep) && !jobs.Any(j => j.Id == dep) && !jobs.Take(i).Any(j => j.Id == dep))
                        errors.Add($"{where}: after names an unknown job '{dep}'.");
            }
            if (errors.Count > 0) throw new GestureException(ErrorCodes.BadRequest, string.Join(" ", errors));
            foreach (var job in jobs)
                _jobs.Add(new Entry(job, new JobStatus { Id = job.Id!, State = JobState.Queued, Judgment = job.Judgment, Brain = job.Brain, PostedAt = DateTime.UtcNow })
                    { WatchSeq = _eyes.LatestSeq });
        }
        foreach (var job in jobs) _eyes.Add(PerceptionEvent.Note, $"job {job.Id} posted: {Short(job.Judgment)}");
        _wake.Release();
        return jobs.Select(j => j.Id!).ToList();
    }

    public IReadOnlyList<JobStatus> List(bool includeFinished = true)
    {
        lock (_gate) return _jobs.Where(e => includeFinished || !e.Status.Final).Select(e => Copy(e.Status)).ToList();
    }

    /// <summary>Jobs that reached a final state after the given result number.</summary>
    public IReadOnlyList<JobStatus> FinishedAfter(long resultSeq, string? brain = null)
    {
        lock (_gate)
            return _jobs.Where(e => e.Status.Final && e.Status.ResultSeq > resultSeq && (brain is null || e.Status.Brain == brain))
                .Select(e => Copy(e.Status)).ToList();
    }

    public long ResultSeq => Interlocked.Read(ref _resultSeq);

    public int Cancel(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet();
        var n = 0;
        List<JobStatus> changed = new();
        lock (_gate)
        {
            foreach (var e in _jobs.Where(e => set.Contains(e.Status.Id) && e.Status.State is JobState.Queued or JobState.Waiting))
            {
                Finish(e, JobState.Cancelled, "cancelled by a brain");
                changed.Add(Copy(e.Status));
                n++;
            }
        }
        foreach (var s in changed) Raise(s);
        _wake.Release();
        return n;
    }

    // ------------------------------------------------------------------ the loop

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await _wake.WaitAsync(TimeSpan.FromMilliseconds(250), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            List<Entry> ready;
            List<Entry> watch = new();
            List<JobStatus> ended = new();
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                foreach (var e in _jobs.Where(e => e.Status.State == JobState.Queued))
                {
                    var deps = (e.Spec.After ?? new()).Select(d => _jobs.FirstOrDefault(x => x.Status.Id == d)).ToList();
                    var broken = deps.FirstOrDefault(d => d is null || (d.Status.Final && d.Status.State != JobState.Done));
                    if (broken is not null)
                    {
                        Finish(e, JobState.Cancelled, $"not run: job {broken?.Status.Id} it comes after ended as {broken?.Status.State.ToString().ToLowerInvariant()}");
                        ended.Add(Copy(e.Status));
                    }
                    else if (!e.Triggered && now - e.Status.PostedAt > TimeSpan.FromMilliseconds(e.Spec.QueueTimeoutMs))
                    {
                        Finish(e, JobState.Failed, $"waited {e.Spec.QueueTimeoutMs} ms for its turn; nothing was done");
                        ended.Add(Copy(e.Status));
                    }
                }
                // Ready: dependencies done, lane free, and not more than there are free hands.
                ready = new List<Entry>();
                var lanes = new HashSet<string>(_busyLanes);
                var candidates = new List<Entry>();
                foreach (var e in _jobs.Where(e => e.Status.State == JobState.Queued))
                {
                    if ((e.Spec.After ?? new()).Any(d => _jobs.First(x => x.Status.Id == d).Status.State != JobState.Done)) continue;
                    if (e.Spec.When is not null && !e.Triggered)
                    {
                        // Pre-posted: watch for its situation without holding a hand.
                        e.Status.State = JobState.Waiting;
                        watch.Add(e);
                        continue;
                    }
                    candidates.Add(e);
                }
                // Hands go to the highest priority first; between equals, to the brain using the fewest
                // hands right now, then to the one served longest ago, then in posting order. One busy
                // brain cannot starve the others.
                var using_ = _jobs.Where(e => (e.ReservedHand is not null || e.Status.State == JobState.Running) && !e.Status.Final)
                    .GroupBy(e => e.Spec.Brain ?? "").ToDictionary(g => g.Key, g => g.Count());
                while (_freeHands.Count > 0 && candidates.Count > 0)
                {
                    var top = candidates.Max(e => e.Spec.Priority);
                    var pick = candidates.Where(e => e.Spec.Priority == top)
                        .OrderBy(e => using_.GetValueOrDefault(e.Spec.Brain ?? ""))
                        .ThenBy(e => _lastServed.GetValueOrDefault(e.Spec.Brain ?? ""))
                        .ThenBy(e => e.Status.PostedAt)
                        .First();
                    candidates.Remove(pick);
                    if (pick.Spec.Lane is { } lane && !lanes.Add(lane)) continue;
                    // Reserve the hand now, so a job never decides without a hand to run on.
                    pick.ReservedHand = _freeHands.Dequeue();
                    pick.Status.State = JobState.Deciding;
                    using_[pick.Spec.Brain ?? ""] = using_.GetValueOrDefault(pick.Spec.Brain ?? "") + 1;
                    _lastServed[pick.Spec.Brain ?? ""] = ++_serveSeq;
                    ready.Add(pick);
                }
                foreach (var e in ready) if (e.Spec.Lane is { } l) _busyLanes.Add(l);
            }
            foreach (var s in ended) Raise(s);
            foreach (var e in watch)
            {
                Raise(Copy(e.Status));
                _ = WatchFor(e);
            }
            if (ready.Count == 0) continue;
            foreach (var e in ready) Raise(Copy(e.Status));
            _ = DecideAndRun(ready);
        }
    }

    /// <summary>Hold a pre-posted job until its situation appears, then queue it to run straight away.</summary>
    private async Task WatchFor(Entry e)
    {
        var since = DateTime.UtcNow;
        var r = await _eyes.WaitAsync(new[] { e.Spec.When! }, TimeSpan.FromMilliseconds(e.Spec.WhenTimeoutMs), since, e.WatchSeq ?? _eyes.LatestSeq, _cts.Token)
            .ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null).ConfigureAwait(false);
        JobStatus? changed = null;
        lock (_gate)
        {
            if (e.Status.State != JobState.Waiting) return; // cancelled meanwhile
            if (r is { Met: true })
            {
                e.Triggered = true;
                e.Status.State = JobState.Queued;
                e.Status.Detail = $"saw {r.Description} after {r.ElapsedMs} ms";
            }
            else
            {
                Finish(e, JobState.Skipped, $"the predicted situation ({e.Spec.When!.Describe}) did not happen within {e.Spec.WhenTimeoutMs} ms");
            }
            changed = Copy(e.Status);
        }
        Raise(changed);
        if (changed.State == JobState.Skipped) _eyes.Add(PerceptionEvent.Note, $"job {e.Status.Id} skipped: {changed.Detail}");
        _wake.Release();
    }

    private async Task DecideAndRun(List<Entry> ready)
    {
        // One batched pass through the decision model for everything that became ready together.
        var needModel = ready.Where(e => !e.Spec.Direct).ToList();
        var decisions = new Dictionary<Entry, Decision>();
        if (needModel.Count > 0)
        {
            var context = _context();
            var requests = needModel.Select(e => new DecisionRequest(Jobs.StateText(e.Spec, context),
                e.Spec.Options.Select(o => (o.Name, o.Description)).Append((Jobs.None, (string?)Jobs.NoneDescription)).ToList())).ToList();
            try
            {
                var answers = await _decider.DecideAsync(requests, _cts.Token).ConfigureAwait(false);
                for (var i = 0; i < needModel.Count; i++)
                {
                    decisions[needModel[i]] = answers[i];
                    try { Decided?.Invoke(needModel[i].Status.Id, requests[i], answers[i]); } catch { /* logging never stops the board */ }
                }
            }
            catch (Exception ex)
            {
                foreach (var e in needModel) Escalate(e, $"the decision model failed: {ex.Message}");
                needModel.Clear();
            }
        }
        foreach (var e in ready.Where(e => e.Spec.Direct))
            decisions[e] = new Decision(e.Spec.Options[0].Name, new Dictionary<string, double> { [e.Spec.Options[0].Name] = 1.0 }, 1.0, "brain (direct)", 0);

        foreach (var e in ready.Where(decisions.ContainsKey))
        {
            var d = decisions[e];
            lock (_gate)
            {
                e.Status.Chosen = d.Choice;
                e.Status.Confidence = Math.Round(d.Confidence, 4);
                e.Status.Probabilities = d.Probabilities.ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 4));
                e.Status.DecidedBy = d.Engine;
                e.Status.DecideMs = d.Ms;
            }
            var option = e.Spec.Options.FirstOrDefault(o => o.Name == d.Choice);
            if (option is null)
            {
                if (d.Confidence >= _policy.Skip) Complete(e, JobState.Skipped, $"the decision model judged no action is needed ({d.Confidence:0.00})");
                else Escalate(e, $"the decision model could not tell what to do (best: {d.Choice} at {d.Confidence:0.00})");
                continue;
            }
            var needed = option.Destructive ? _policy.ActDestructive : _policy.Act;
            if (d.Confidence < needed)
            {
                Escalate(e, $"'{d.Choice}' only reached {d.Confidence:0.00}; {(option.Destructive ? "destructive actions need" : "acting needs")} {needed:0.00}");
                continue;
            }
            _ = RunOnHand(e, option);
        }
        _wake.Release();
    }

    private async Task RunOnHand(Entry e, JobOption option)
    {
        int hand;
        lock (_gate)
        {
            hand = e.ReservedHand!.Value;
            e.ReservedHand = null;
            e.Status.Hand = hand;
            e.Status.State = JobState.Running;
        }
        Raise(Copy(e.Status));
        var sw = Stopwatch.StartNew();
        try
        {
            var playbook = option.Routine is { } routineName ? Routines!.Expand(routineName, option.Args)
                : option.Run is { } run ? (option.Args is null ? run : RoutineStore.Fill(run, option.Args)) : null;
            if (playbook is not null)
            {
                var result = await new PlaybookRunner(_arbiter, _eyes, _decider, _policy, _context) { Route = e.Spec.Input }
                    .RunAsync(hand, playbook, e.Spec.Judgment, _cts.Token).ConfigureAwait(false);
                lock (_gate) e.Status.Trace = result.Trace.ToList();
                if (option.Routine is { } used) Routines?.Record(used, result.State == JobState.Done);
                if (result.State == JobState.Done && option.SaveAs is { } save && Routines is not null)
                {
                    var saved = Routines.Save(save, option.Run!);
                    _eyes.Add(PerceptionEvent.Note, $"routine '{saved.Name}' saved from job {e.Status.Id}" + (saved.Params.Count > 0 ? $" (takes {string.Join(", ", saved.Params)})" : ""));
                }
                _eyes.Add(PerceptionEvent.Action, $"hand {hand} ran playbook '{option.Name}' for job {e.Status.Id}: {result.State.ToString().ToLowerInvariant()}", cursor: hand);
                if (result.State != JobState.Done)
                {
                    Complete(e, result.State, result.Detail, sw.ElapsedMilliseconds);
                    return;
                }
            }
            else
            {
                await _arbiter.RunAsync(hand, option.Do!, e.Spec.Input, _cts.Token).ConfigureAwait(false);
                _eyes.Add(PerceptionEvent.Action, $"hand {hand} did '{option.Name}' for job {e.Status.Id}", cursor: hand);
            }
            if (e.Spec.Expect is { } expect)
            {
                var r = await _eyes.WaitAsync(new[] { expect }, TimeSpan.FromMilliseconds(e.Spec.ExpectTimeoutMs), _cts.Token).ConfigureAwait(false);
                if (!r.Met)
                {
                    Complete(e, JobState.Failed, $"did '{option.Name}', but {expect.Describe} did not happen within {e.Spec.ExpectTimeoutMs} ms", sw.ElapsedMilliseconds);
                    return;
                }
            }
            Complete(e, JobState.Done, $"did '{option.Name}'" + (e.Spec.Expect is null ? "" : $" and saw {e.Spec.Expect.Describe}"), sw.ElapsedMilliseconds);
        }
        catch (GestureException ex) { Complete(e, ex.Code == ErrorCodes.Paused ? JobState.NeedsBrain : JobState.Failed, ex.Message, sw.ElapsedMilliseconds); }
        catch (OperationCanceledException) { Complete(e, JobState.Cancelled, "the board shut down", sw.ElapsedMilliseconds); }
        catch (Exception ex) { Complete(e, JobState.Failed, ex.Message, sw.ElapsedMilliseconds); }
        finally
        {
            lock (_gate) _freeHands.Enqueue(hand);
            _wake.Release();
        }
    }

    private void Escalate(Entry e, string why) => Complete(e, JobState.NeedsBrain, why);

    private void Complete(Entry e, JobState state, string detail, long? runMs = null)
    {
        lock (_gate)
        {
            Finish(e, state, detail);
            e.Status.RunMs = runMs;
        }
        _eyes.Add(PerceptionEvent.Note, $"job {e.Status.Id} {state.ToString().ToLowerInvariant()}: {detail}");
        Raise(Copy(e.Status));
    }

    /// <summary>Must hold the lock.</summary>
    private void Finish(Entry e, JobState state, string detail)
    {
        if (e.ReservedHand is { } h)
        {
            // Decided not to act: the hand goes back unused.
            _freeHands.Enqueue(h);
            e.ReservedHand = null;
        }
        e.Status.State = state;
        e.Status.Detail = detail;
        e.Status.EndedAt = DateTime.UtcNow;
        e.Status.ResultSeq = Interlocked.Increment(ref _resultSeq);
        if (e.Spec.Lane is { } lane) _busyLanes.Remove(lane);
    }

    private void Raise(JobStatus s)
    {
        try { Changed?.Invoke(s); } catch { /* a listener must never stop the board */ }
    }

    private static JobStatus Copy(JobStatus s) => new()
    {
        Id = s.Id, State = s.State, Judgment = s.Judgment, Chosen = s.Chosen, Confidence = s.Confidence,
        Probabilities = s.Probabilities is null ? null : new(s.Probabilities), DecidedBy = s.DecidedBy, Hand = s.Hand,
        Detail = s.Detail, Brain = s.Brain, Trace = s.Trace?.ToList(), PostedAt = s.PostedAt, EndedAt = s.EndedAt, DecideMs = s.DecideMs, RunMs = s.RunMs, ResultSeq = s.ResultSeq,
    };

    private static string Short(string s) => s.Length <= 80 ? s : s[..77] + "...";

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
    }

    private sealed class Entry
    {
        public Entry(JobSpec spec, JobStatus status) { Spec = spec; Status = status; }
        public JobSpec Spec { get; }
        public JobStatus Status { get; }
        public int? ReservedHand { get; set; }
        public bool Triggered { get; set; }
        /// <summary>Events after this count for the job's when-condition (set when it was posted).</summary>
        public long? WatchSeq { get; set; }
    }
}
