using System.Text.Json.Serialization;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Board;

/// <summary>
/// One job a brain posts. It carries the brain's judgment in words and the actions that could carry
/// it out; the decision model picks one (or none) and a free hand does it. Coordinates in the
/// gestures are physical screen pixels.
/// </summary>
public sealed class JobSpec
{
    public string? Id { get; set; }
    /// <summary>What the brain concluded and wants done, in plain words. The decision model reads this.</summary>
    public string Judgment { get; set; } = "";
    /// <summary>The candidate actions. A "none" option (do nothing) is always added.</summary>
    public List<JobOption> Options { get; set; } = new();
    /// <summary>Jobs that must have finished successfully first.</summary>
    public List<string>? After { get; set; }
    /// <summary>Jobs in the same lane run one at a time, in posting order (e.g. one per window).</summary>
    public string? Lane { get; set; }
    /// <summary>
    /// Pre-posting: hold the job until this happens (after its dependencies finish), then decide and run it
    /// at once - no brain turn between the situation appearing and the action. If it does not happen
    /// within when_timeout_ms, the job is skipped (the predicted situation did not arise).
    /// </summary>
    public WatchCondition? When { get; set; }
    public int WhenTimeoutMs { get; set; } = 30_000;
    /// <summary>How the hand's input reaches the app for this job: real, auto, direct or concurrent (null = the hand's default).</summary>
    public InputRoute? Input { get; set; }
    /// <summary>The brain that posted it (set by the server); each brain's looks report its own jobs.</summary>
    public string? Brain { get; set; }
    /// <summary>What should be true after the action; the job fails if it is not, within the timeout.</summary>
    public WatchCondition? Expect { get; set; }
    public int ExpectTimeoutMs { get; set; } = 3000;
    /// <summary>How long the job may wait for its turn before it is given up.</summary>
    public int QueueTimeoutMs { get; set; } = 120_000;
    /// <summary>Skip the decision model: run the only option directly (the brain has decided). Not allowed for destructive options.</summary>
    public bool Direct { get; set; }
    /// <summary>Higher goes first when hands are short (default 0; 10 = urgent). Between equals, brains share the hands fairly.</summary>
    public int Priority { get; set; }
}

public sealed class JobOption
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>The gesture that carries this option out (a sequence for several steps).</summary>
    public Gesture? Do { get; set; }
    /// <summary>Or a playbook: steps with waits and branches that run without the brain.</summary>
    public Playbook? Run { get; set; }
    /// <summary>Or a saved routine, by name, filled in with args.</summary>
    public string? Routine { get; set; }
    /// <summary>Values for the {{placeholders}} of run or routine.</summary>
    public Dictionary<string, string>? Args { get; set; }
    /// <summary>If this option's playbook succeeds, keep it as a routine (placeholders and all).</summary>
    public SaveAs? SaveAs { get; set; }
    /// <summary>Deleting, overwriting, sending, closing without saving... needs a more confident decision.</summary>
    public bool Destructive { get; set; }
}

public enum JobState { Queued, Deciding, Waiting, Running, Done, Skipped, Failed, NeedsBrain, Cancelled }

public sealed class JobStatus
{
    public string Id { get; set; } = "";
    public JobState State { get; set; }
    public string Judgment { get; set; } = "";
    public string? Chosen { get; set; }
    public double? Confidence { get; set; }
    public Dictionary<string, double>? Probabilities { get; set; }
    public string? DecidedBy { get; set; }
    public int? Hand { get; set; }
    public string? Detail { get; set; }
    public string? Brain { get; set; }
    /// <summary>What a playbook did, step by step.</summary>
    public List<string>? Trace { get; set; }
    public DateTime PostedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public long? DecideMs { get; set; }
    public long? RunMs { get; set; }
    public long ResultSeq { get; set; }

    [JsonIgnore] public bool Final => State is JobState.Done or JobState.Skipped or JobState.Failed or JobState.NeedsBrain or JobState.Cancelled;
}

/// <summary>What the decision model is asked: the situation, and the named options.</summary>
public sealed record DecisionRequest(string State, IReadOnlyList<(string Name, string? Description)> Options);

/// <summary>The decision model's answer: its pick, every option's probability, and max(p).</summary>
public sealed record Decision(string Choice, IReadOnlyDictionary<string, double> Probabilities, double Confidence, string Engine, long Ms);

public interface IDecider
{
    string Name { get; }
    /// <summary>Decide several requests in one pass where the engine can batch them.</summary>
    Task<IReadOnlyList<Decision>> DecideAsync(IReadOnlyList<DecisionRequest> requests, CancellationToken ct);
}

/// <summary>When to act on a decision.</summary>
public sealed record DecisionPolicy
{
    /// <summary>Minimum probability on the chosen option to act on a normal option.</summary>
    public double Act { get; init; } = 0.6;
    /// <summary>Minimum probability to act on a destructive option.</summary>
    public double ActDestructive { get; init; } = 0.9;
    /// <summary>Minimum probability on "none" to drop a job as not needed (below it, the brain is asked).</summary>
    public double Skip { get; init; } = 0.6;
}

/// <summary>No decision model installed: only jobs the brain marked direct, or with one safe option, run.</summary>
public sealed class DirectOnlyDecider : IDecider
{
    public string Name => "none";
    public Task<IReadOnlyList<Decision>> DecideAsync(IReadOnlyList<DecisionRequest> requests, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Decision>>(requests.Select(r =>
        {
            var real = r.Options.Where(o => o.Name != Jobs.None).ToList();
            var probs = r.Options.ToDictionary(o => o.Name, o => real.Count == 1 && o.Name == real[0].Name ? 1.0 : 0.0);
            return real.Count == 1
                ? new Decision(real[0].Name, probs, 1.0, Name, 0)
                : new Decision(Jobs.None, probs, 0.0, Name, 0);
        }).ToList());
}

public static class Jobs
{
    public const string None = "none";
    public const string NoneDescription = "do nothing: the judgment does not call for any of these actions, or is unclear";

    /// <summary>The text the decision model reads.</summary>
    public static string StateText(JobSpec job, string? context) =>
        "Judgment: " + job.Judgment.Trim() + (string.IsNullOrWhiteSpace(context) ? "" : "\nCurrent situation: " + context.Trim());
}
