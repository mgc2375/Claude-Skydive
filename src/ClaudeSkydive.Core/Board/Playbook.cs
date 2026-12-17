using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Board;

/// <summary>
/// A short plan a brain hands over so the hands can carry on without it: act, wait for what should
/// happen, branch on what does happen, ask the decision model when the right branch is a judgment
/// call, and only come back to the brain when something unexpected happens. It runs locally at the
/// speed of the screen, with no brain turn between steps.
///
/// Each step is exactly one of:
///   do      a gesture (runs uninterrupted)
///   wait    until any condition holds; else (on timeout): "fail" (default), "continue", or a step id
///   when    branches: the first condition to hold picks the step to go to; else as for wait
///   choose  ask the decision model which option fits now; each option names the step to go to
///   go      jump to a step id
///   end     "done", "fail" or "ask" (hand back to the brain), with say = why
/// Running off the end is "done".
/// </summary>
public sealed class Playbook
{
    public List<PlayStep> Steps { get; set; } = new();
    /// <summary>The whole playbook must finish within this.</summary>
    public int TimeoutMs { get; set; } = 60_000;
    /// <summary>
    /// When the screen surprises a wait (an unexpected dialog, or nothing happening), let the decision
    /// model handle it - accept, dismiss, wait or retry - before giving up. At most MaxRecoveries times.
    /// </summary>
    public bool Recover { get; set; } = true;
    public int MaxRecoveries { get; set; } = 2;
    /// <summary>
    /// React to any new window during a wait at once, instead of when the wait times out. Only for a hand
    /// working alone: with several hands busy, another hand's dialog would look like a surprise to this one.
    /// </summary>
    public bool WatchDialogs { get; set; }
}

public sealed class PlayStep
{
    public string? Id { get; set; }
    public Gesture? Do { get; set; }
    public List<WatchCondition>? Wait { get; set; }
    public List<PlayBranch>? When { get; set; }
    public List<PlayChoice>? Choose { get; set; }
    public string? Go { get; set; }
    public string? End { get; set; }
    public string? Say { get; set; }
    public int TimeoutMs { get; set; } = 5000;
    public string? Else { get; set; }
}

public sealed class PlayBranch
{
    public WatchCondition If { get; set; } = null!;
    public string Go { get; set; } = "";
}

public sealed class PlayChoice
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Go { get; set; } = "";
}

public sealed record PlaybookResult(JobState State, string Detail, IReadOnlyList<string> Trace);

public static class PlaybookCheck
{
    public const int MaxSteps = 200;

    /// <summary>Problems with a playbook, before anything runs.</summary>
    public static IEnumerable<string> Problems(Playbook p)
    {
        if (p.Steps.Count is 0 or > MaxSteps) yield return $"a playbook has 1-{MaxSteps} steps.";
        var ids = new HashSet<string>();
        foreach (var s in p.Steps.Where(s => s.Id is not null))
            if (!ids.Add(s.Id!)) yield return $"step id '{s.Id}' is used twice.";
        bool Target(string? t) => t is null or "fail" or "continue" or "done" || ids.Contains(t);
        for (var i = 0; i < p.Steps.Count; i++)
        {
            var s = p.Steps[i];
            var where = $"step {i + 1}{(s.Id is null ? "" : $" ({s.Id})")}";
            var kinds = new[] { s.Do is not null, s.Wait is not null, s.When is not null, s.Choose is not null, s.Go is not null, s.End is not null }.Count(x => x);
            if (kinds != 1) yield return $"{where}: give exactly one of do, wait, when, choose, go, end.";
            if (s.Do is SequenceGesture { Atomic: false }) yield return $"{where}: a do step runs uninterrupted; use separate steps instead of a non-atomic sequence.";
            if (s.Wait is { Count: 0 }) yield return $"{where}: wait needs at least one condition.";
            if (s.When is { Count: 0 }) yield return $"{where}: when needs at least one branch.";
            if (s.Choose is { Count: < 1 }) yield return $"{where}: choose needs options.";
            if (s.TimeoutMs is < 0 or > 120_000) yield return $"{where}: timeout_ms is 0-120000.";
            if (s.End is not null and not ("done" or "fail" or "ask")) yield return $"{where}: end is done, fail or ask.";
            foreach (var t in new[] { s.Go, s.Else }.Concat(s.When?.Select(b => b.Go) ?? Enumerable.Empty<string>()).Concat(s.Choose?.Select(c => c.Go) ?? Enumerable.Empty<string>()))
                if (!Target(t)) yield return $"{where}: there is no step '{t}' to go to.";
            if (s.Choose is not null && s.Choose.Select(c => c.Name).Distinct().Count() != s.Choose.Count) yield return $"{where}: choose option names must be distinct.";
        }
    }
}

/// <summary>Runs one playbook on one hand.</summary>
public sealed class PlaybookRunner
{
    public const int MaxStepsExecuted = 1000;

    private readonly Arbiter _arbiter;
    private readonly PerceptionHub _eyes;
    private readonly IDecider _decider;
    private readonly DecisionPolicy _policy;
    private readonly Func<string?> _context;

    /// <summary>The input route for the playbook's gestures (null = the hand's default).</summary>
    public InputRoute? Route { get; init; }

    public PlaybookRunner(Arbiter arbiter, PerceptionHub eyes, IDecider decider, DecisionPolicy policy, Func<string?> context)
    {
        _arbiter = arbiter; _eyes = eyes; _decider = decider; _policy = policy; _context = context;
    }

    public async Task<PlaybookResult> RunAsync(int hand, Playbook p, string judgment, CancellationToken ct)
    {
        var trace = new List<string>();
        string? lastRecoveryDetail = null;
        var index = p.Steps.Select((s, i) => (s.Id, i)).Where(x => x.Id is not null).ToDictionary(x => x.Id!, x => x.i);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(p.TimeoutMs);
        // What counts as "new" for a wait: anything after the most recent action began.
        var since = DateTime.UtcNow;
        var sinceSeq = _eyes.LatestSeq;
        var at = 0;
        var lastDo = -1;
        var recoveries = 0;
        var recovery = new Recovery(_arbiter, _eyes, _decider, _policy);

        // A surprise during a wait: let recovery try; returns the step to continue at, or null to give up.
        async Task<int?> Recover(string expected, int waitStep)
        {
            if (!p.Recover || recoveries >= p.MaxRecoveries) return null;
            recoveries++;
            var r = await recovery.TryAsync(hand, judgment, expected, sinceSeq, Route, budget.Token).ConfigureAwait(false);
            trace.Add($"recovery: {r.Detail}");
            if (r.Action == RecoveryAction.None) { lastRecoveryDetail = r.Detail; return null; }
            since = DateTime.UtcNow;
            sinceSeq = _eyes.LatestSeq;
            return r.Action == RecoveryAction.Retry && lastDo >= 0 ? lastDo : waitStep;
        }
        try
        {
            for (var executed = 0; executed < MaxStepsExecuted; executed++)
            {
                if (at >= p.Steps.Count) return new(JobState.Done, Summary(trace, "finished"), trace);
                var step = p.Steps[at];
                var name = step.Id ?? $"#{at + 1}";
                int? Jump(string? target, string why)
                {
                    trace.Add($"{name}: {why}");
                    return target switch
                    {
                        null or "fail" => null,
                        "continue" => at + 1,
                        "done" => p.Steps.Count,
                        _ => index[target],
                    };
                }

                if (step.Do is { } gesture)
                {
                    since = DateTime.UtcNow;
                    sinceSeq = _eyes.LatestSeq;
                    await _arbiter.RunAsync(hand, gesture, Route, budget.Token).ConfigureAwait(false);
                    trace.Add($"{name}: {gesture.Describe}");
                    lastDo = at;
                    at++;
                }
                else if (step.Wait is { } conditions)
                {
                    // An unexpected window opening is a surprise worth reacting to at once, not at the timeout.
                    var watch = p.Recover && p.WatchDialogs ? conditions.Append(new UiCondition { Kind = UiKinds.WindowOpened }).ToList() : conditions;
                    var r = await _eyes.WaitAsync(watch, TimeSpan.FromMilliseconds(step.TimeoutMs), since, sinceSeq, budget.Token).ConfigureAwait(false);
                    var expected = string.Join(" or ", conditions.Select(c => c.Describe));
                    if (r.Met && r.Index < conditions.Count) { trace.Add($"{name}: saw {r.Description} after {r.ElapsedMs} ms"); at++; }
                    else
                    {
                        trace.Add($"{name}: " + (r.Met ? "an unexpected window opened" : $"nothing of [{expected}] within {step.TimeoutMs} ms"));
                        if (await Recover(expected, at).ConfigureAwait(false) is { } resume) { at = resume; continue; }
                        if (r.Met && step.Else is null)
                            return new(JobState.NeedsBrain, Summary(trace, lastRecoveryDetail ?? $"an unexpected window opened while waiting for {expected}"), trace);
                        var next = Jump(step.Else, "giving up on the wait");
                        if (next is null) return new(lastRecoveryDetail is null ? JobState.Failed : JobState.NeedsBrain,
                            Summary(trace, lastRecoveryDetail ?? $"expected {expected}, but it did not happen"), trace);
                        at = next.Value;
                    }
                }
                else if (step.When is { } branches)
                {
                    var r = await _eyes.WaitAsync(branches.Select(b => b.If).ToList(), TimeSpan.FromMilliseconds(step.TimeoutMs), since, sinceSeq, budget.Token).ConfigureAwait(false);
                    if (!r.Met && step.Else is null or "fail")
                    {
                        // None of the expected outcomes: a surprise; recovery may fix it, else hand back.
                        trace.Add($"{name}: none of the branches within {step.TimeoutMs} ms");
                        if (await Recover(string.Join(" or ", branches.Select(b => b.If.Describe)), at).ConfigureAwait(false) is { } resume) { at = resume; continue; }
                        return new(JobState.NeedsBrain, Summary(trace, lastRecoveryDetail ?? "the screen did not do any of the things this playbook expected"), trace);
                    }
                    var next = r.Met ? Jump(branches[r.Index!.Value].Go, $"saw {r.Description}") : Jump(step.Else, $"none of the branches within {step.TimeoutMs} ms");
                    if (next is null)
                        return new(r.Met ? JobState.Failed : JobState.NeedsBrain, Summary(trace, "the screen did not do any of the things this playbook expected"), trace);
                    at = next.Value;
                }
                else if (step.Choose is { } choices)
                {
                    var request = new DecisionRequest(Jobs.StateText(new JobSpec { Judgment = judgment }, _context()),
                        choices.Select(c => (c.Name, c.Description)).Append((Jobs.None, (string?)Jobs.NoneDescription)).ToList());
                    var d = (await _decider.DecideAsync(new[] { request }, budget.Token).ConfigureAwait(false))[0];
                    var choice = choices.FirstOrDefault(c => c.Name == d.Choice);
                    if (choice is null || d.Confidence < _policy.Act)
                        return new(JobState.NeedsBrain, Summary(trace, $"{name}: the decision model was not sure which way to go (best: {d.Choice} at {d.Confidence:0.00})"), trace);
                    at = Jump(choice.Go, $"decision model chose '{choice.Name}' ({d.Confidence:0.00})")!.Value;
                }
                else if (step.Go is { } go)
                {
                    at = Jump(go, $"go to {go}") ?? p.Steps.Count;
                }
                else
                {
                    var say = step.Say ?? "";
                    trace.Add($"{name}: end {step.End} {say}".TrimEnd());
                    return step.End switch
                    {
                        "fail" => new(JobState.Failed, Summary(trace, say.Length > 0 ? say : "the playbook ended in failure"), trace),
                        "ask" => new(JobState.NeedsBrain, Summary(trace, say.Length > 0 ? say : "the playbook asks for the brain"), trace),
                        _ => new(JobState.Done, Summary(trace, say.Length > 0 ? say : "finished"), trace),
                    };
                }
            }
            return new(JobState.Failed, Summary(trace, $"stopped after {MaxStepsExecuted} steps (a loop?)"), trace);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(JobState.Failed, Summary(trace, $"the playbook did not finish within {p.TimeoutMs} ms"), trace);
        }
    }

    private static string Summary(List<string> trace, string outcome) =>
        trace.Count == 0 ? outcome : $"{outcome} ({trace.Count} step(s); last: {trace[^1]})";
}
