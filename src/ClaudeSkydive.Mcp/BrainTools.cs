using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Mcp;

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
                 "A 'said' event is the person speaking to you (\"Claude, ...\" with their talk key): it is their instruction - do it; " +
                 "'this' or 'here' in it means the close-up of where their mouse was. To wait for the person's next instruction, " +
                 "look with until [{type: said}] and a long timeout_ms. " +
                 "Optionally wait first until something happens (until), so you never poll or guess delays. " +
                 "Your coordinates for jobs are pixel positions in the TOP part of this image (the full-screen view).")]
    public static Task<CallToolResult> Look(CursorSession s,
        [Description("Wait until any of these happens before looking (up to timeout_ms). Omit to look now.")] ConditionInput[]? until = null,
        [Description("How long to wait for 'until', 0-120000 ms (default 5000).")] int timeout_ms = 5000,
        [Description("Image budget in tokens (default 3000; more = sharper close-ups).")] int budget_tokens = 3000,
        [Description("0 = primary monitor (default).")] int? monitor = null,
        [Description("png for lossless (small text), jpeg default.")] string? format = null,
        [Description("auto (default): an image only when something changed since your last look - and with the NVIDIA layer on, " +
                     "not even then if the change is already described in words (digest events); always; never.")] string? image = null,
        [Description("Look at your team area only (its id): its part of the screen and its events. Your coordinates are then in that picture.")] string? area = null,
        [Description("Your name on the team, if you are a helper agent sharing this connection (the lead gives it to you). Omit otherwise.")] string? brain = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var p = new LookParams
            {
                Monitor = monitor ?? s.Monitor ?? 0, BudgetTokens = budget_tokens, TimeoutMs = timeout_ms, Format = format ?? "jpeg",
                Until = until?.Select((c, i) => ToCondition(s, c, i)).ToList(),
                Image = image ?? "auto", Brain = s.BrainName, Area = area,
            };
            var r = await s.Daemon.CallAsync<LookResult>(LiveMethods.Look, p, ct);
            s.Mapping = r.Mapping;
            s.Monitor = p.Monitor;
            return r.ImageBase64.Length == 0 ? Text(Describe(r)) : Result(Convert.FromBase64String(r.ImageBase64), r.MimeType, Describe(r));
        });

    [McpServerTool(Name = "post_jobs")]
    [Description("Post jobs for the hands and return at once (do not wait; look later). Each job is your judgment in words plus the " +
                 "actions that could carry it out; the decision model picks the right one (or none) and a free hand does it, several " +
                 "jobs at once. An option is steps (one uninterrupted action) or a playbook (act, wait, branch on what happens, ask the " +
                 "decision model, end) that runs without you - use playbooks for anything with more than one screen change. " +
                 "when: pre-post a job that fires the moment a predicted situation appears (a dialog, a value) with no look in between. " +
                 "after orders jobs, lane keeps jobs in one window one at a time, expect checks the result, destructive marks " +
                 "delete/overwrite/send options. direct: true runs a single safe option without the decision model.")]
    public static Task<CallToolResult> PostJobs(CursorSession s,
        [Description("The jobs. Coordinates are pixel positions in your latest look.")] JobInput[] jobs,
        [Description("Your name on the team, if you are a helper agent sharing this connection (the lead gives it to you). Omit otherwise.")] string? brain = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            if (s.Mapping is null) throw new DaemonException(ErrorCodes.BadRequest, "Look first: coordinates are positions in your latest look.");
            var specs = jobs.Select((j, i) => ToSpec(s, j, i)).ToList();
            var r = await s.Daemon.CallAsync<PostResult>(LiveMethods.Post, new PostParams { Jobs = specs, Brain = s.BrainName }, ct);
            return Text($"Posted {r.Ids.Count} job(s): {string.Join(", ", r.Ids)}. They run now; look to see results.");
        });

    [McpServerTool(Name = "remember_image")]
    [Description("Remember what is in an area of your latest look (an icon, a button, a label) under a name. Steps can then target it " +
                 "(target_image) and conditions wait for it (seen/gone), found on screen by the PC wherever it appears, with no look needed.")]
    public static Task<CallToolResult> RememberImage(CursorSession s, string name,
        [Description("Area in look-image pixels: left.")] double x, double y, double width, double height,
        [Description("Your name on the team, if you are a helper agent sharing this connection (the lead gives it to you). Omit otherwise.")] string? brain = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var tl = s.ToScreen(x, y);
            var m = s.Mapping!;
            var region = new[] { tl.X, tl.Y, Math.Max(1, (int)Math.Round(width * m.Scale)), Math.Max(1, (int)Math.Round(height * m.Scale)) };
            var r = await s.Daemon.CallAsync<RememberResult>(LiveMethods.Remember, new RememberParams { Name = name, Region = region }, ct);
            return Text($"Remembered '{r.Remembered}' ({r.Width}x{r.Height} screen px). Remembered images: {string.Join(", ", r.Images)}.");
        });

    [McpServerTool(Name = "read_text", ReadOnly = true)]
    [Description("Read the text in an area (or the whole screen) on the PC and get it back as text with positions in your look's " +
                 "coordinates - much cheaper than an image when you only need words, numbers or values.")]
    public static Task<CallToolResult> ReadText(CursorSession s, double? x = null, double? y = null, double? width = null, double? height = null,
        [Description("Your name on the team, if you are a helper agent sharing this connection (the lead gives it to you). Omit otherwise.")] string? brain = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            int[]? region = null;
            if (x is not null || y is not null || width is not null || height is not null)
            {
                if (x is null || y is null || width is null || height is null) throw new DaemonException(ErrorCodes.BadRequest, "give x, y, width and height, or none.");
                var tl = s.ToScreen(x.Value, y.Value);
                region = new[] { tl.X, tl.Y, Math.Max(1, (int)Math.Round(width.Value * s.Mapping!.Scale)), Math.Max(1, (int)Math.Round(height.Value * s.Mapping.Scale)) };
            }
            var r = await s.Daemon.CallAsync<ReadResult>(LiveMethods.Read, new ReadParams { Region = region }, ct);
            var sb = new StringBuilder($"{r.Lines.Count} line(s):\n");
            foreach (var l in r.Lines)
            {
                var where = s.Mapping is null ? l.Bounds.ToString() : $"({s.Mapping.ToImage(new PointPx(l.Bounds.X, l.Bounds.Y)).X:0},{s.Mapping.ToImage(new PointPx(l.Bounds.X, l.Bounds.Y)).Y:0})";
                sb.AppendLine($"  {where} {l.Text}");
            }
            return Text(sb.ToString());
        });

    public sealed class RememberResult
    {
        public string Remembered { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public List<string> Images { get; set; } = new();
    }

    public sealed class ReadResult { public List<Sight.TextHit> Lines { get; set; } = new(); }

    [McpServerTool(Name = "routines", ReadOnly = true)]
    [Description("Saved routines: playbooks that worked before, by name, with the values they take and how often they succeeded. " +
                 "Use one as a job option (routine + args): no playbook to write, no turns while it runs.")]
    public static Task<CallToolResult> Routines(CursorSession s, CancellationToken ct = default) =>
        Guard(async () =>
        {
            var r = await s.Daemon.CallAsync<RoutinesResult>(LiveMethods.Routines, null, ct);
            if (r.Routines.Count == 0) return Text("No routines yet. Save one with save_as on a playbook option that succeeds.");
            var sb = new StringBuilder();
            foreach (var x in r.Routines)
                sb.AppendLine($"- {x.Name}({string.Join(", ", x.Params)}): {x.Description ?? "no description"} [{x.Successes}/{x.Uses} succeeded, {x.Playbook.Steps.Count} steps]");
            return Text(sb.ToString());
        });

    public sealed class RoutinesResult { public List<Routine> Routines { get; set; } = new(); }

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
        [Description("Hold the job until this happens, then run it at once (pre-posting).")]
        public ConditionInput? When { get; set; }
        public int? WhenTimeoutMs { get; set; }
        public bool? Direct { get; set; }
        [Description("How the hand's clicks reach the app: auto (default: straight to the window where possible, else the shared cursor), " +
                     "direct (straight to the window only: many hands in one window at once), concurrent (direct, and the app handles it " +
                     "on a separate thread at the same time - only for apps that tolerate it), access (through the app's accessibility layer, no pointer), " +
                     "real (the shared cursor).")]
        public string? Input { get; set; }
        [Description("Higher runs first when hands are short (0 default, 10 urgent).")]
        public int? Priority { get; set; }
    }

    public sealed class PlayStepInput
    {
        public string? Id { get; set; }
        [Description("Steps to do as one uninterrupted action (like cursor_sequence steps).")]
        public CursorTools.SequenceStep[]? Do { get; set; }
        [Description("Wait until any of these happens.")]
        public ConditionInput[]? Wait { get; set; }
        [Description("Branches: the first condition to happen picks the step id to go to.")]
        public BranchInput[]? When { get; set; }
        [Description("Ask the decision model which option fits now; each names the step id to go to.")]
        public ChoiceInput[]? Choose { get; set; }
        public string? Go { get; set; }
        [Description("done, fail, or ask (hand back to the brain).")]
        public string? End { get; set; }
        public string? Say { get; set; }
        public int? TimeoutMs { get; set; }
        [Description("On timeout for wait/when: fail (default), continue, done, or a step id.")]
        public string? Else { get; set; }
    }

    public sealed class BranchInput
    {
        public ConditionInput If { get; set; } = null!;
        public string Go { get; set; } = "";
    }

    public sealed class ChoiceInput
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Go { get; set; } = "";
    }

    public sealed class OptionInput
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        [Description("Steps for one uninterrupted action, like cursor_sequence: {action: click|double_click|right_click|drag|move|hover|scroll|type|keys|wait, ...}.")]
        public CursorTools.SequenceStep[]? Steps { get; set; }
        [Description("Or a playbook: [{id?, do|wait|when|choose|go|end, timeout_ms?, else?}] that runs without you.")]
        public PlayStepInput[]? Playbook { get; set; }
        public int? PlaybookTimeoutMs { get; set; }
        [Description("Or a saved routine by name (see routines), filled in with args.")]
        public string? Routine { get; set; }
        [Description("Values for {{placeholders}} in the playbook or routine, e.g. {\"width\": \"926\"}.")]
        public Dictionary<string, string>? Args { get; set; }
        [Description("If this playbook succeeds, save it as a routine under this name. Write {{name}} in its text for values that change.")]
        public string? SaveAs { get; set; }
        public string? SaveDescription { get; set; }
        [Description("true: all steps at once (only ui steps: fill a form, tick a column of boxes in one go).")]
        public bool? Parallel { get; set; }
        public bool? Destructive { get; set; }
    }

    public sealed class ConditionInput
    {
        [Description("changed (an area changes), stable (an area stays still for ms), ui (a window/menu/focus/value event), " +
                     "seen (text, a remembered image, a control, or something described in words is on screen), gone (it is not), " +
                     "looks (a statement about the screen is true, judged by NVIDIA's vision: looks = the statement), " +
                     "control (a control, asked of the app, is in a state: enabled, value_equals / value_contains, toggled, selected, expanded; present: false = gone), " +
                     "said (the person spoke an instruction to Claude; text: words it must contain, optional).")]
        public string Type { get; set; } = "";
        [Description("seen/gone: the text to look for (read on the PC, no image needed). said: words the instruction must contain.")]
        public string? Text { get; set; }
        [Description("seen/gone: a remembered image's name.")]
        public string? Image { get; set; }
        [Description("seen/gone: something described in words, found by NVIDIA's vision. looks: the statement to check (\"the door now shows FD30S\").")]
        public string? Looks { get; set; }
        [Description("seen/gone: a control, as the app describes it ({name, role, automation_id, window} or {id}).")]
        public Access.UiQuery? Element { get; set; }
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
        [Description("control: wait for this exact value (ignoring case).")]
        public string? ValueEquals { get; set; }
        public bool? Enabled { get; set; }
        public bool? Toggled { get; set; }
        public bool? Selected { get; set; }
        public bool? Expanded { get; set; }
        [Description("control: false = wait until no such control exists (a dialog closed).")]
        public bool? Present { get; set; }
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
                var where = $"job {index + 1} option '{o.Name}'";
                var kinds = (o.Steps is { Length: > 0 } ? 1 : 0) + (o.Playbook is { Length: > 0 } ? 1 : 0) + (o.Routine is null ? 0 : 1);
                if (kinds != 1) throw new DaemonException(ErrorCodes.BadRequest, $"{where}: give steps, a playbook or a routine (one of them).");
                return new JobOption
                {
                    Name = o.Name, Description = o.Description, Destructive = o.Destructive ?? false,
                    Do = o.Steps is { Length: > 0 } st ? Gesture(s, st, o.Parallel ?? false) : null,
                    Run = o.Playbook is { Length: > 0 } pb ? new Board.Playbook
                    {
                        TimeoutMs = o.PlaybookTimeoutMs ?? 60_000,
                        Steps = pb.Select((p, k) => ToPlayStep(s, p, $"{where} playbook step {k + 1}")).ToList(),
                    } : null,
                    Routine = o.Routine,
                    Args = o.Args,
                    SaveAs = o.SaveAs is null ? null : new SaveAs { Name = o.SaveAs, Description = o.SaveDescription },
                };
            }).ToList(),
            After = j.After?.ToList(),
            Lane = j.Lane,
            Expect = j.Expect is null ? null : ToCondition(s, j.Expect, index),
            ExpectTimeoutMs = j.ExpectTimeoutMs ?? 3000,
            When = j.When is null ? null : ToCondition(s, j.When, index),
            WhenTimeoutMs = j.WhenTimeoutMs ?? 30_000,
            Direct = j.Direct ?? false,
            Priority = j.Priority ?? 0,
            Input = j.Input is null ? null : j.Input.Trim().ToLowerInvariant() switch
            {
                "auto" => InputRoute.Auto, "direct" => InputRoute.Direct, "concurrent" => InputRoute.Concurrent, "real" => InputRoute.Real,
                "access" or "accessibility" => InputRoute.Access,
                _ => throw new DaemonException(ErrorCodes.BadRequest, $"job {index + 1}: input is auto, direct, concurrent, access or real."),
            },
        };
    }

    private static Gesture Gesture(CursorSession s, CursorTools.SequenceStep[] steps, bool parallel = false)
    {
        var built = steps.Select((st, k) => CursorTools.BuildStep(s, st, k)).ToList();
        return built.Count == 1 && built[0] is not WaitGesture ? built[0] : new SequenceGesture { Steps = built, Atomic = true, Parallel = parallel };
    }

    private static PlayStep ToPlayStep(CursorSession s, PlayStepInput p, string where)
    {
        try
        {
            return new PlayStep
            {
                Id = p.Id,
                Do = p.Do is { Length: > 0 } d ? Gesture(s, d) : null,
                Wait = p.Wait?.Select((c, i) => ToCondition(s, c, i)).ToList(),
                When = p.When?.Select((b, i) => new PlayBranch { If = ToCondition(s, b.If, i), Go = b.Go }).ToList(),
                Choose = p.Choose?.Select(c => new PlayChoice { Name = c.Name, Description = c.Description, Go = c.Go }).ToList(),
                Go = p.Go, End = p.End, Say = p.Say, TimeoutMs = p.TimeoutMs ?? 5000, Else = p.Else,
            };
        }
        catch (DaemonException ex) { throw new DaemonException(ex.Code, $"{where}: {ex.Message}"); }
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
            "said" => new SaidCondition { TextContains = c.Text },
            "stable" => new StableCondition { Region = Region(), Ms = c.Ms ?? 300 },
            "ui" => new UiCondition { Kind = c.Kind, NameContains = c.NameContains, ControlType = c.ControlType, WindowContains = c.WindowContains, ValueContains = c.ValueContains },
            "seen" or "gone" => new SeenCondition
            {
                Present = c.Type.Trim().Equals("seen", StringComparison.OrdinalIgnoreCase),
                Target = (c.Text is null ? 0 : 1) + (c.Image is null ? 0 : 1) + (c.Element is null ? 0 : 1) + (c.Looks is null ? 0 : 1) != 1
                    ? throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: seen/gone needs text, image, element or looks (one of them).")
                    : new Sight.Target { Text = c.Text, Image = c.Image, Element = c.Element, Looks = c.Looks, Region = Region() },
            },
            "looks" => new LooksCondition
            {
                Statement = c.Looks ?? throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: looks needs the statement (looks)."),
                Region = Region(),
            },
            "control" => new ControlCondition
            {
                Element = c.Element ?? throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: control needs element."),
                Region = Region(), Present = c.Present ?? true, Enabled = c.Enabled, ValueContains = c.ValueContains, ValueEquals = c.ValueEquals,
                Toggled = c.Toggled, Selected = c.Selected, Expanded = c.Expanded,
            },
            _ => throw new DaemonException(ErrorCodes.BadRequest, $"condition {index + 1}: type is changed, stable, ui, seen, gone, control or looks."),
        };
    }

    // ------------------------------------------------------------------ output

    private static string Describe(LookResult r)
    {
        var m = r.Mapping;
        var sb = new StringBuilder();
        if (r.Waited is not null) sb.AppendLine($"Waited: {System.Text.Json.JsonSerializer.Serialize(r.Waited, Json.Options)}");
        if (r.NoImage is not null) sb.AppendLine($"No image: {r.NoImage}.");
        sb.AppendLine($"Top {m.ImageWidth}x{m.ImageHeight} of the image is the whole screen (1 px = {m.Scale:0.##} screen px): use its coordinates.");
        foreach (var c in r.Crops) sb.AppendLine($"Close-up {c.Label}");
        if (r.Paused is not null) sb.AppendLine($"PAUSED: {r.Paused}");
        if (r.Area is not null) sb.AppendLine($"This look is of your area {r.Area.Name} only.");
        if (r.Remote is not null) sb.AppendLine($"NVIDIA vision: {r.Remote}");
        if (r.Team is not null) sb.AppendLine(r.Team.Replace("team:", "Team:"));
        if (r.Notes.Count > 0)
        {
            sb.AppendLine("Notes for you:");
            foreach (var n in r.Notes) sb.AppendLine("  " + n.Line());
        }
        if (r.Focus is not null) sb.AppendLine($"Keyboard focus: {UiTools.Line(r.Focus, m)}");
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
        if (r.OthersFinished > 0) sb.AppendLine($"Other brains' jobs finished since your last look: {r.OthersFinished}.");
        if (r.Open.Count > 0) sb.AppendLine($"Open: {string.Join(", ", r.Open.Select(j => $"{j.Id} [{j.State}]" + (j.Brain is { } b && b != r.Brain ? $" ({b})" : "")))}");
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
        (j.Detail is null ? "" : $": {j.Detail}") +
        (j.Trace is { Count: > 0 } t && j.State != JobState.Done ? $"\n      trace: {string.Join(" | ", t.TakeLast(6))}" : "");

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
