using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MultiCursor.Board;
using MultiCursor.Perception;

namespace MultiCursor.Mcp;

/// <summary>
/// Tools for a brain: look at what happened, and post jobs for the hands. The brain judges; the
/// decision model on the PC picks the action for each job and free hands carry the jobs out in
/// parallel. Coordinates are pixel positions in the brain's latest look (the top, full-screen part
/// of the image).
/// </summary>
[McpServerToolType]
public static class BrainTools
{
    [McpServerTool(Name = "look", ReadOnly = true)]
    [Description("See what happened since your last look: the screen (downscaled) with sharp close-ups of everything that changed, " +
                 "the events (windows, dialogs, focus, field values, hands' actions), and which of your jobs finished or need you. " +
                 "Optionally wait first until something happens (until), so you never poll or guess delays. " +
                 "Your coordinates for jobs are pixel positions in the TOP part of this image (the full-screen view).")]
    public static Task<CallToolResult> Look(CursorSession s,
        [Description("Wait until any of these happens before looking (up to timeout_ms). Omit to look now.")] ConditionInput[]? until = null,
        [Description("How long to wait for 'until', 0-120000 ms (default 5000).")] int timeout_ms = 5000,
        [Description("Image budget in tokens (default 3000; more = sharper close-ups).")] int budget_tokens = 3000,
        [Description("0 = primary monitor (default).")] int? monitor = null,
        [Description("png for lossless (small text), jpeg default.")] string? format = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            var p = new LookParams
            {
                Monitor = monitor ?? s.Monitor ?? 0, BudgetTokens = budget_tokens, TimeoutMs = timeout_ms, Format = format ?? "jpeg",
                Until = until?.Select((c, i) => ToCondition(s, c, i)).ToList(),
            };
            var r = await s.Daemon.CallAsync<LookResult>(LiveMethods.Look, p, ct);
            s.Mapping = r.Mapping;
            s.Monitor = p.Monitor;
            return Result(Convert.FromBase64String(r.ImageBase64), r.MimeType, Describe(r));
        });

    [McpServerTool(Name = "post_jobs")]
    [Description("Post jobs for the hands and return at once (do not wait; look later). Each job is your judgment in words plus the " +
                 "actions that could carry it out; the decision model picks the right one (or none) and a free hand does it, several " +
                 "jobs at once. Use after to order jobs, lane to keep jobs that touch the same window one at a time, expect to have " +
                 "the result checked, destructive on options that delete/overwrite/send. direct: true runs a single safe option " +
                 "without the decision model when you have already decided.")]
    public static Task<CallToolResult> PostJobs(CursorSession s,
        [Description("The jobs. Coordinates are pixel positions in your latest look.")] JobInput[] jobs,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            if (s.Mapping is null) throw new DaemonException(ErrorCodes.BadRequest, "Look first: coordinates are positions in your latest look.");
            var specs = jobs.Select((j, i) => ToSpec(s, j, i)).ToList();
            var r = await s.Daemon.CallAsync<PostResult>(LiveMethods.Post, new PostParams { Jobs = specs }, ct);
            return Text($"Posted {r.Ids.Count} job(s): {string.Join(", ", r.Ids)}. They run now; look to see results.");
        });

    [McpServerTool(Name = "jobs", ReadOnly = true)]
    [Description("Every job on the board with its state, the decision model's choice and confidence, and the outcome.")]
    public static Task<CallToolResult> Jobs(CursorSession s, CancellationToken ct = default) =>
        Guard(async () =>
        {
            var r = await s.Daemon.CallAsync<ListResult>(LiveMethods.List, null, ct);
            var sb = new StringBuilder($"Decision model: {r.Decider}. Hands: {string.Join(", ", r.Hands)}.\n");
            foreach (var j in r.Jobs) sb.AppendLine(JobLine(j));
            return Text(sb.ToString());
        });

    [McpServerTool(Name = "cancel_jobs")]
    [Description("Cancel jobs that have not started running.")]
    public static Task<CallToolResult> CancelJobs(CursorSession s, string[] ids, CancellationToken ct = default) =>
        Guard(async () =>
        {
            var r = await s.Daemon.CallAsync<CancelResult>(LiveMethods.Cancel, new CancelParams { Ids = ids.ToList() }, ct);
            return Text($"Cancelled {r.Cancelled} job(s).");
        });

    // ------------------------------------------------------------------ inputs

    public sealed class JobInput
    {
        public string? Id { get; set; }
        [Description("What you concluded and want done, in plain words (the decision model reads this).")]
        public string Judgment { get; set; } = "";
        [Description("Candidate actions, each {name, description, steps, destructive?}. Do-nothing is added for you.")]
        public OptionInput[] Options { get; set; } = Array.Empty<OptionInput>();
        public string[]? After { get; set; }
        public string? Lane { get; set; }
        public ConditionInput? Expect { get; set; }
        public int? ExpectTimeoutMs { get; set; }
        public bool? Direct { get; set; }
    }

    public sealed class OptionInput
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        [Description("The steps, like cursor_sequence: {action: click|double_click|right_click|drag|move|hover|scroll|type|keys|wait, ...}.")]
        public CursorTools.SequenceStep[] Steps { get; set; } = Array.Empty<CursorTools.SequenceStep>();
        public bool? Destructive { get; set; }
    }

    public sealed class ConditionInput
    {
        [Description("changed (an area changes), stable (an area stays still for ms), ui (a window/menu/focus/value event).")]
        public string Type { get; set; } = "";
        [Description("Area in look-image pixels; omit for the whole screen.")]
        public double? X { get; set; }
        public double? Y { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
        public int? Ms { get; set; }
        [Description("ui: window_opened, window_closed, focus, menu_opened, menu_closed, value.")]
        public string? Kind { get; set; }
        public string? NameContains { get; set; }
        public string? ControlType { get; set; }
        public string? WindowContains { get; set; }
        public string? ValueContains { get; set; }
    }

    public sealed class PostResult { public List<string> Ids { get; set; } = new(); }
    public sealed class ListResult
    {
        public List<JobStatus> Jobs { get; set; } = new();
        public List<int> Hands { get; set; } = new();
        public string Decider { get; set; } = "";
    }
    public sealed class CancelResult { public int Cancelled { get; set; } }

    private static JobSpec ToSpec(CursorSession s, JobInput j, int index)
    {
        if (j.Options.Length == 0) throw new DaemonException(ErrorCodes.BadRequest, $"job {index + 1}: give at least one option.");
        return new JobSpec
        {
            Id = j.Id,
            Judgment = j.Judgment,
            Options = j.Options.Select(o =>
            {
                if (o.Steps.Length == 0) throw new DaemonException(ErrorCodes.BadRequest, $"job {index + 1} option '{o.Name}': give its steps.");
                var steps = o.Steps.Select((st, k) => CursorTools.BuildStep(s, st, k)).ToList();
                return new JobOption
                {
                    Name = o.Name, Description = o.Description, Destructive = o.Destructive ?? false,
                    Do = steps.Count == 1 && steps[0] is not WaitGesture ? steps[0] : new SequenceGesture { Steps = steps, Atomic = true },
                };
            }).ToList(),
            After = j.After?.ToList(),
            Lane = j.Lane,
            Expect = j.Expect is null ? null : ToCondition(s, j.Expect, index),
            ExpectTimeoutMs = j.ExpectTimeoutMs ?? 3000,
            Direct = j.Direct ?? false,
        };
    }

    private static WatchCondition ToCondition(CursorSession s, ConditionInput c, int index)
    {
        int[]? Region()
        {
            if (c.X is null && c.Y is null && c.Width is null && c.Height is null) return null;
            if (c.X is null || c.Y is null || c.Width is null || c.Height is null)
                throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: give x, y, width and height, or none of them.");
            var tl = s.ToScreen(c.X.Value, c.Y.Value);
            var m = s.Mapping!;
            return new[] { tl.X, tl.Y, Math.Max(1, (int)Math.Round(c.Width.Value * m.Scale)), Math.Max(1, (int)Math.Round(c.Height.Value * m.Scale)) };
        }
        return c.Type.Trim().ToLowerInvariant() switch
        {
            "changed" => new ChangedCondition { Region = Region() },
            "stable" => new StableCondition { Region = Region(), Ms = c.Ms ?? 300 },
            "ui" => new UiCondition { Kind = c.Kind, NameContains = c.NameContains, ControlType = c.ControlType, WindowContains = c.WindowContains, ValueContains = c.ValueContains },
            _ => throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: type is changed, stable or ui."),
        };
    }

    // ------------------------------------------------------------------ output

    private static string Describe(LookResult r)
    {
        var m = r.Mapping;
        var sb = new StringBuilder();
        if (r.Waited is not null) sb.AppendLine($"Waited: {System.Text.Json.JsonSerializer.Serialize(r.Waited, Json.Options)}");
        sb.AppendLine($"Top {m.ImageWidth}x{m.ImageHeight} of the image is the whole screen (1 px = {m.Scale:0.##} screen px): use its coordinates.");
        foreach (var c in r.Crops) sb.AppendLine($"Close-up {c.Label}");
        if (r.Paused is not null) sb.AppendLine($"PAUSED: {r.Paused}");
        sb.AppendLine($"Decision model: {r.Decider}; hands: {string.Join(", ", r.Hands)}.");
        var needs = r.Finished.Where(j => j.State == JobState.NeedsBrain).ToList();
        if (needs.Count > 0)
        {
            sb.AppendLine("NEEDS YOU:");
            foreach (var j in needs) sb.AppendLine("  " + JobLine(j));
        }
        var done = r.Finished.Where(j => j.State != JobState.NeedsBrain).ToList();
        if (done.Count > 0)
        {
            sb.AppendLine("Finished:");
            foreach (var j in done) sb.AppendLine("  " + JobLine(j));
        }
        if (r.Open.Count > 0) sb.AppendLine($"Open: {string.Join(", ", r.Open.Select(j => $"{j.Id} [{j.State}]"))}");
        if (r.Events.Count > 0)
        {
            sb.AppendLine($"Events{(r.EventsDropped > 0 ? $" (latest {r.Events.Count}; {r.EventsDropped} older not shown)" : "")}:");
            foreach (var e in r.Events) sb.AppendLine($"  {e.At:HH:mm:ss.fff} {Translate(e, m)}");
        }
        return sb.ToString();
    }

    private static string Translate(PerceptionEvent e, ScreenMapping m)
    {
        if (e.Ui?.Bounds is { } b)
        {
            var (x, y) = m.ToImage(new PointPx(b.X, b.Y));
            return $"{e.Kind}: {e.Ui.ControlType ?? "element"} '{e.Ui.Name ?? e.Ui.AutomationId}'" + (e.Ui.Window is { } w ? $" in '{w}'" : "") +
                   (e.Ui.Value is { } v ? $" = '{v}'" : "") + $" at ({x:0},{y:0}) {b.Width / m.Scale:0}x{b.Height / m.Scale:0}";
        }
        if (e.Kind == PerceptionEvent.Screen && e.Regions is { Count: > 0 } rs)
            return "screen changed at " + string.Join(", ", rs.Take(4).Select(r =>
            {
                var (x, y) = m.ToImage(new PointPx(r.X, r.Y));
                return $"({x:0},{y:0}) {r.Width / m.Scale:0}x{r.Height / m.Scale:0}";
            })) + (rs.Count > 4 ? $" and {rs.Count - 4} more" : "");
        return $"{e.Kind}: {e.Text}";
    }

    private static string JobLine(JobStatus j) =>
        $"{j.Id} [{j.State}]" + (j.Chosen is null ? "" : $" chose '{j.Chosen}'" + (j.Confidence is { } c ? $" ({c:0.00}, {j.DecidedBy})" : "")) +
        (j.Detail is null ? "" : $": {j.Detail}");

    private static async Task<CallToolResult> Guard(Func<Task<CallToolResult>> body)
    {
        try { return await body(); }
        catch (DaemonException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = $"{ex.Code}: {ex.Message}" } } }; }
        catch (DaemonUnavailableException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = ex.Message } } }; }
    }

    private static CallToolResult Result(byte[] image, string mime, string text) => new()
    {
        Content = new List<ContentBlock> { ImageContentBlock.FromBytes(image, mime), new TextContentBlock { Text = text } },
    };

    private static CallToolResult Text(string text) => new() { Content = new List<ContentBlock> { new TextContentBlock { Text = text } } };
}
