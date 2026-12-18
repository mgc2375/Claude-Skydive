using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ClaudeSkydive.Board;

namespace ClaudeSkydive.Mcp;

/// <summary>
/// Several brains on one desktop as a team: a lead splits the work into areas, helpers claim them,
/// nobody's jobs touch an area someone else has, and notes pass between them. The hands are shared,
/// fairly.
/// </summary>
[McpServerToolType]
public static class TeamTools
{
    private const string BrainDoc = "Your team name if you are a helper agent sharing this connection; omit if you are the lead or work alone.";

    [McpServerTool(Name = "team_plan")]
    [Description("LEAD: split big work into areas for several brains (helper agents) to do at once: by level, discipline, window, " +
                 "list of items, or part of the screen. Returns a brief to give each helper agent you start (one per helper, with its name). " +
                 "While a helper has an area, no other brain's job can touch it.")]
    public static Task<CallToolResult> Plan(CursorSession s,
        [Description("The areas.")] AreaInput[] areas,
        [Description("How many helper briefs to write (0-16). Start one helper agent per brief, in parallel.")] int helpers = 0,
        [Description(BrainDoc)] string? brain = null,
        CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var specs = areas.Select((a, i) => new Area
            {
                Id = a.Id ?? "", Name = a.Name, Description = a.Description, Window = a.Window, Items = a.Items?.ToList(),
                Region = Region(s, a, i),
            }).ToList();
            var r = await s.Daemon.CallAsync<PlanResult>(LiveMethods.TeamPlan, new TeamPlanParams { Brain = s.BrainName, Areas = specs }, ct);
            var sb = new StringBuilder($"Planned {r.Areas.Count} area(s).\n{r.Status}");
            var n = Math.Clamp(helpers, 0, 16);
            if (n > 0)
            {
                sb.AppendLine().AppendLine($"Start {n} helper agent(s) now, in parallel, each with one of these briefs:");
                for (var i = 1; i <= n; i++) sb.AppendLine().AppendLine($"--- brief for helper{i} ---").AppendLine(Brief($"helper{i}", s.BrainName));
                sb.AppendLine().AppendLine("Then watch with team_status and look; answer notes; plan more areas if needed.");
            }
            return Text(sb.ToString());
        });

    [McpServerTool(Name = "team_claim")]
    [Description("Take an area to work on (the one named, or the next open one). While it is yours, other brains' jobs cannot touch it, " +
                 "and jobs you post into it run one at a time in its lane. Then look with area: <id>.")]
    public static Task<CallToolResult> Claim(CursorSession s,
        [Description("Area id or name; omit for the next open one.")] string? area = null,
        [Description(BrainDoc)] string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var r = await s.Daemon.CallAsync<AreaResult>(LiveMethods.TeamClaim, new TeamClaimParams { Brain = s.BrainName, Area = area }, ct);
            if (r.Area is null) return Text("No open areas left. If you are a helper, you are finished: say so and stop.");
            return Text($"You have area [{r.Area.Id}] {r.Area.Name}.\n{r.Area.Line()}\nNext: look with area \"{r.Area.Id}\".");
        });

    [McpServerTool(Name = "team_done")]
    [Description("Finish your area: done (with what you did), blocked (with why: the lead sees it), or open (give it back).")]
    public static Task<CallToolResult> Done(CursorSession s, string area,
        [Description("done (default), blocked, or open.")] string outcome = "done",
        [Description("What was done, or what blocks it, in a sentence.")] string? note = null,
        [Description(BrainDoc)] string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var state = outcome.Trim().ToLowerInvariant() switch
            {
                "done" or "" => AreaState.Done,
                "blocked" => AreaState.Blocked,
                "open" or "release" => AreaState.Open,
                _ => throw new DaemonException(ErrorCodes.BadRequest, "outcome is done, blocked or open."),
            };
            var r = await s.Daemon.CallAsync<AreaResult>(LiveMethods.TeamRelease,
                new TeamReleaseParams { Brain = s.BrainName, Area = area, State = state, Outcome = note }, ct);
            return Text($"Area {r.Area!.Name}: {state.ToString().ToLowerInvariant()}. Take the next one with team_claim.\n{r.Status}");
        });

    [McpServerTool(Name = "team_note")]
    [Description("Leave a note for another brain (by name), for whoever has an area (by area id), or for everyone (omit to). " +
                 "Use it instead of acting in someone else's area. Notes show up in their next look.")]
    public static Task<CallToolResult> Note(CursorSession s, string text,
        [Description("A brain's name or an area id; omit for everyone.")] string? to = null,
        [Description("The area the note is about, if any.")] string? area = null,
        [Description(BrainDoc)] string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var r = await s.Daemon.CallAsync<NoteResult>(LiveMethods.TeamNote, new TeamNoteParams { Brain = s.BrainName, To = to, Area = area, Text = text }, ct);
            return Text($"Note left: {r.Note.Line()}");
        });

    [McpServerTool(Name = "tell_user")]
    [Description("Show the person a short message in the caption at the bottom of their screen (one line; a few seconds). " +
                 "Use it to answer what they said to you (said events), say a job is done, or ask a quick question - " +
                 "they answer by talking (\"Claude, ...\"). Keep it short: \"Done: 14 doors tagged on Level 2.\"")]
    public static Task<CallToolResult> Tell(CursorSession s, string text,
        [Description("How long to show it, 2-30 s (default 6).")] int seconds = 6,
        [Description(BrainDoc)] string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            await s.Daemon.CallAsync<System.Text.Json.Nodes.JsonObject>(LiveMethods.Tell, new TellParams { Text = text, Seconds = seconds, Brain = s.BrainName }, ct);
            return Text("Shown.");
        });

    [McpServerTool(Name = "team_status", ReadOnly = true)]
    [Description("The team: every area, who has it, what is done or blocked, and which brains are active.")]
    public static Task<CallToolResult> Status(CursorSession s, [Description(BrainDoc)] string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var r = await s.Daemon.CallAsync<StatusResult>(LiveMethods.TeamStatus, new TeamStatusParams { Brain = s.BrainName }, ct);
            return Text(r.Status);
        });

    /// <summary>What a helper agent needs to know, to start from nothing.</summary>
    internal static string Brief(string name, string lead) => $"""
        You are "{name}", a helper on a claude-skydive team led by "{lead}". You share the desktop and its hands with other brains.
        Pass brain: "{name}" to EVERY claude-skydive tool you call (look, post_jobs, team_*, ui_*, read_text, remember_image).
        1. team_claim (no area) to take the next open area. If there is none, say you are finished and stop.
        2. look with area: <its id> - you see only your area. Coordinates you give are positions in YOUR latest look.
        3. Do the area's work with post_jobs (playbooks for anything with more than one screen change; ui steps for named controls).
           Look again (with until) to see results. Jobs in your area run one at a time; other brains' areas are off-limits.
        4. Read "Notes for you" in each look. If something needs doing in another brain's area, team_note them instead of acting.
        5. team_done with a one-sentence note when the area is finished, or outcome "blocked" with why. Then go back to 1.
        Do not stop until team_claim says no areas are left.
        """;

    // ------------------------------------------------------------------ inputs and results

    public sealed class AreaInput
    {
        public string? Id { get; set; }
        public string Name { get; set; } = "";
        [Description("What to do in it, for the helper who takes it.")]
        public string? Description { get; set; }
        [Description("Its part of the screen, in your latest look's pixels (x, y, width, height); its helper's looks show only this.")]
        public double? X { get; set; }
        public double? Y { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
        [Description("A window title (contains): controls in that window belong to the area.")]
        public string? Window { get; set; }
        [Description("The items the area covers (levels, rooms, sheets...).")]
        public string[]? Items { get; set; }
    }

    public sealed class PlanResult { public List<Area> Areas { get; set; } = new(); public string Status { get; set; } = ""; }
    public sealed class AreaResult { public Area? Area { get; set; } public string Status { get; set; } = ""; }
    public sealed class NoteResult { public TeamNote Note { get; set; } = null!; }
    public sealed class StatusResult { public string Status { get; set; } = ""; public List<Area> Areas { get; set; } = new(); }

    private static int[]? Region(CursorSession s, AreaInput a, int i)
    {
        if (a.X is null && a.Y is null && a.Width is null && a.Height is null) return null;
        if (a.X is null || a.Y is null || a.Width is null || a.Height is null)
            throw new DaemonException(ErrorCodes.BadRequest, $"area {i + 1}: give x, y, width and height, or none.");
        var tl = s.ToScreen(a.X.Value, a.Y.Value);
        var m = s.Mapping!;
        return new[] { tl.X, tl.Y, Math.Max(1, (int)Math.Round(a.Width.Value * m.Scale)), Math.Max(1, (int)Math.Round(a.Height.Value * m.Scale)) };
    }

    private static async Task<CallToolResult> Guard(Func<Task<CallToolResult>> body)
    {
        try { return await body(); }
        catch (DaemonException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = $"{ex.Code}: {ex.Message}" } } }; }
        catch (DaemonUnavailableException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = ex.Message } } }; }
    }

    private static CallToolResult Text(string t) => new() { Content = new List<ContentBlock> { new TextContentBlock { Text = t } } };
}
