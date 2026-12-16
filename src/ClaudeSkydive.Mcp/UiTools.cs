using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ClaudeSkydive.Access;
using ClaudeSkydive.Board;

namespace ClaudeSkydive.Mcp;

/// <summary>
/// The apps' own description of their controls (Windows UI Automation): names, roles, values, what
/// each can do. Reading it costs no image; acting through it needs no pointer and no turn.
/// </summary>
[McpServerToolType]
public static class UiTools
{
    [McpServerTool(Name = "ui_tree", ReadOnly = true)]
    [Description("The controls of a window as the app itself describes them: role, name, value, state, what each can do, and where it is " +
                 "(in your latest screenshot / look's coordinates). Exact names and values with no image and no reading. Each line starts with " +
                 "an [id] you can give back as element {id} to act on that control. Defaults to the foreground window.")]
    public static Task<CallToolResult> Tree(CursorSession s,
        [Description("Window title (contains) to read instead of the foreground window.")] string? window = null,
        [Description("Or the control to start from, e.g. {id} from an earlier tree or {name, role}.")] UiQuery? root = null,
        [Description("Only controls inside this area of your latest image: x, y, width, height.")] double? x = null, double? y = null, double? width = null, double? height = null,
        [Description("How deep, 1-30 (default 6).")] int depth = 6,
        [Description("At most this many controls (default 200).")] int max = 200,
        string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var q = root ?? (window is null ? null : new UiQuery());
            if (q is not null && window is not null) q.Window = window;
            var r = await s.Daemon.CallAsync<TreeResult>(LiveMethods.UiTree,
                new UiTreeParams { Root = q, Region = Region(s, x, y, width, height), Depth = depth, Max = max }, ct);
            var sb = new StringBuilder();
            foreach (var n in r.Nodes) sb.Append(' ', n.Depth * 2).AppendLine(Line(n.Element, s.Mapping));
            if (r.Truncated) sb.AppendLine("... (more controls: ask for a smaller window, area, depth, or a root)");
            if (r.Nodes.Count == 0) sb.AppendLine("No controls there (the app may not describe its contents: use look / read_text instead).");
            return Text(sb.ToString());
        });

    [McpServerTool(Name = "ui_find", ReadOnly = true)]
    [Description("Find controls by name (contains, any case), role (button, edit, check_box, combo_box, list_item, tree_item, menu_item, " +
                 "tab_item, ...), automation_id and/or window title. Reading order. Give a result's {id} as element to act on it.")]
    public static Task<CallToolResult> Find(CursorSession s,
        string? name = null, string? role = null, string? automation_id = null, string? window = null,
        [Description("name must match exactly (ignoring case).")] bool exact = false,
        double? x = null, double? y = null, double? width = null, double? height = null,
        int max = 20, string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var q = new UiQuery { Name = name, Role = role, AutomationId = automation_id, Window = window, Exact = exact };
            var r = await s.Daemon.CallAsync<FindResult>(LiveMethods.UiFind,
                new UiFindParams { Element = q, Region = Region(s, x, y, width, height), Max = max }, ct);
            if (r.Controls.Count == 0) return Text($"No {q.Describe} found.");
            var sb = new StringBuilder($"{r.Controls.Count} control(s):\n");
            foreach (var e in r.Controls) sb.AppendLine("  " + Line(e, s.Mapping));
            return Text(sb.ToString());
        });

    [McpServerTool(Name = "ui_at", ReadOnly = true)]
    [Description("What control is at a point of your latest image, as the app describes it.")]
    public static Task<CallToolResult> At(CursorSession s, double x, double y, string? brain = null, CancellationToken ct = default) =>
        Guard(async () =>
        {
            s = s.ForBrain(brain);
            var p = s.Mapping is null ? new PointPx((int)x, (int)y) : s.ToScreen(x, y);
            var r = await s.Daemon.CallAsync<AtResult>(LiveMethods.UiAt, new UiAtParams { X = p.X, Y = p.Y }, ct);
            return Text(r.Control is null ? "No control there." : Line(r.Control, s.Mapping));
        });

    [McpServerTool(Name = "ui_do")]
    [Description("Act on a control through the app itself instead of the pointer: press a button, tick a box, pick an item, open a node, " +
                 "set a field's text or a slider's number. No pointer, no keyboard focus, no waiting for other agents: every agent can do " +
                 "this at once. The control is element ({id} from ui_tree / ui_find, or {name, role, automation_id, window}) or the one at x, y.")]
    public static Task<CallToolResult> Do(CursorSession s,
        UiQuery? element = null, double? x = null, double? y = null,
        [Description("click (default: whatever the control does when clicked), invoke, toggle, select, expand, collapse, set_value, set_range, focus, scroll_into_view.")] string? action = null,
        [Description("set_value: the text; set_range: the number.")] string? value = null,
        [Description("Which match, 1 = first.")] int occurrence = 1,
        [Description("true to return a screenshot afterwards.")] bool screenshot_after = false,
        CancellationToken ct = default) =>
        CursorTools.Act(s, () =>
        {
            if (element is null && (x is null || y is null)) throw new DaemonException(ErrorCodes.BadRequest, "give element or x and y.");
            PointPx? p = element is null ? s.ToScreen(x!.Value, y!.Value) : null;
            return new UiGesture { Element = element, Occurrence = occurrence, X = p?.X, Y = p?.Y, Action = CursorTools.ParseUiAction(action), Value = value };
        }, screenshot_after, ct);

    // ------------------------------------------------------------------ plumbing

    public sealed class TreeResult
    {
        public List<UiNode> Nodes { get; set; } = new();
        public bool Truncated { get; set; }
    }

    public sealed class FindResult { public List<UiElement> Controls { get; set; } = new(); }
    public sealed class AtResult { public UiElement? Control { get; set; } }

    /// <summary>A control's line with its position in the agent's image, not the screen.</summary>
    internal static string Line(UiElement e, ScreenMapping? m)
    {
        if (m is null || e.Bounds is not { } b) return e.Line();
        var (x0, y0) = m.ToImage(new PointPx(b.X, b.Y));
        var (x1, y1) = m.ToImage(new PointPx(b.Right, b.Bottom));
        var off = x1 < 0 || y1 < 0 || x0 >= m.ImageWidth || y0 >= m.ImageHeight;
        return (e with { Bounds = null }).Line() + (off ? " (off your image)" : $" @ {x0:0},{y0:0} {x1 - x0:0}x{y1 - y0:0}");
    }

    private static int[]? Region(CursorSession s, double? x, double? y, double? w, double? h)
    {
        if (x is null && y is null && w is null && h is null) return null;
        if (x is null || y is null || w is null || h is null) throw new DaemonException(ErrorCodes.BadRequest, "give x, y, width and height, or none.");
        if (s.Mapping is null) return new[] { (int)x, (int)y, (int)w, (int)h };
        var tl = s.ToScreen(x.Value, y.Value);
        return new[] { tl.X, tl.Y, Math.Max(1, (int)Math.Round(w.Value * s.Mapping.Scale)), Math.Max(1, (int)Math.Round(h.Value * s.Mapping.Scale)) };
    }

    private static async Task<CallToolResult> Guard(Func<Task<CallToolResult>> body)
    {
        try { return await body(); }
        catch (DaemonException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = $"{ex.Code}: {ex.Message}" } } }; }
        catch (DaemonUnavailableException ex) { return new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = ex.Message } } }; }
    }

    private static CallToolResult Text(string t) => new() { Content = new List<ContentBlock> { new TextContentBlock { Text = t } } };
}
