using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ClaudeSkydive.Mcp;

/// <summary>
/// The tools one agent uses to drive its own cursor. Coordinates are pixel positions in the
/// agent's latest screenshot (top-left = 0,0).
/// </summary>
[McpServerToolType]
public static class CursorTools
{
    private const string After = "true to return a fresh screenshot after the action (updates the coordinate space).";

    [McpServerTool(Name = "cursor_screenshot", ReadOnly = true)]
    [Description("Screenshot a monitor. Every other cursor tool takes coordinates as pixel positions in the latest screenshot. " +
                 "Other agents' cursors appear as coloured arrows with their names; yours is named in the reply.")]
    public static Task<CallToolResult> Screenshot(CursorSession s,
        [Description("0 = primary monitor (default), 1.. = others.")] int? monitor = null,
        [Description("jpeg (default, fastest) or png (lossless; use only if small text is unreadable). Applies to later screenshots too.")] string? format = null,
        CancellationToken ct = default) =>
        Guard(s, () =>
        {
            if (format is not null) s.Format = format;
            return TakeScreenshot(s, monitor ?? s.Monitor ?? 0, null, ct);
        });

    [McpServerTool(Name = "cursor_zoom", ReadOnly = true)]
    [Description("A close-up of part of the latest screenshot, at up to full screen resolution, for reading small text or " +
                 "aiming precisely. Does NOT change the coordinate space: keep using coordinates from the full screenshot.")]
    public static Task<CallToolResult> Zoom(CursorSession s,
        [Description("Left edge, in screenshot pixels.")] double x,
        [Description("Top edge, in screenshot pixels.")] double y,
        [Description("Width, in screenshot pixels.")] double width,
        [Description("Height, in screenshot pixels.")] double height,
        CancellationToken ct = default) =>
        Guard(s, async () =>
        {
            var tl = s.ToScreen(x, y);
            var br = s.ToScreen(Math.Min(x + width, s.Mapping!.ImageWidth - 1), Math.Min(y + height, s.Mapping.ImageHeight - 1));
            var region = new[] { tl.X, tl.Y, Math.Max(1, br.X - tl.X), Math.Max(1, br.Y - tl.Y) };
            var shot = await s.Daemon.CallAsync<ScreenshotResult>(Methods.Screenshot,
                new ScreenshotParams { Region = region, MaxWidth = 1280, MaxHeight = 800, Format = "png" }, ct);
            return Result(Convert.FromBase64String(shot.ImageBase64), shot.MimeType,
                $"Close-up of screenshot area ({x:0}, {y:0}) {width:0} x {height:0}, at {1 / shot.Mapping.Scale:0.##}x screen resolution. " +
                "Coordinates for actions still refer to the full screenshot.");
        });

    [McpServerTool(Name = "cursor_move")]
    [Description("Move your cursor's marker without touching the real mouse pointer (other agents are not disturbed). " +
                 "To make the application react to the pointer (hover effects, snapping), use cursor_hover.")]
    public static Task<CallToolResult> Move(CursorSession s, double x, double y, CancellationToken ct = default) =>
        Act(s, () => new MoveGesture { X = s.ToScreen(x, y).X, Y = s.ToScreen(x, y).Y }, false, ct);

    [McpServerTool(Name = "cursor_click")]
    [Description("Click at a point. Runs as one uninterrupted action: no other cursor's input lands in the middle of it. " +
                 "The pointer's arrival is checked before the button goes down; if it lands elsewhere, nothing is clicked.")]
    public static Task<CallToolResult> Click(CursorSession s, double x, double y,
        [Description("left (default), right, middle, x1, x2.")] string button = "left",
        [Description("1 = click, 2 = double click, 3 = triple click.")] int count = 1,
        [Description("Modifier keys held during the click, e.g. [\"ctrl\"] or [\"shift\"].")] string[]? modifiers = null,
        [Description(After)] bool screenshot_after = false,
        CancellationToken ct = default) =>
        Act(s, () =>
        {
            var p = s.ToScreen(x, y);
            return new ClickGesture { X = p.X, Y = p.Y, Button = ParseButton(button), Count = count, Modifiers = modifiers?.ToList() };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_drag")]
    [Description("Press at the first point, move through the others, release at the last: one uninterrupted action " +
                 "(draw a wall, drag a grip, box-select). Give at least two points.")]
    public static Task<CallToolResult> Drag(CursorSession s,
        [Description("Points [[x, y], [x, y], ...] in screenshot pixels.")] double[][] path,
        string button = "left",
        [Description("Modifier keys held during the drag.")] string[]? modifiers = null,
        [Description(After)] bool screenshot_after = false,
        CancellationToken ct = default) =>
        Act(s, () => new DragGesture
        {
            Path = path.Select(p => p.Length == 2
                ? new[] { s.ToScreen(p[0], p[1]).X, s.ToScreen(p[0], p[1]).Y }
                : throw new DaemonException(ErrorCodes.BadRequest, "Each point is [x, y].")).ToList(),
            Button = ParseButton(button),
            Modifiers = modifiers?.ToList(),
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_press")]
    [Description("Press and HOLD a button at a point, for multi-step drags where you need to look in between. While you hold it, " +
                 "you own the mouse and every other agent waits: release with cursor_release as soon as you can (it is released for " +
                 "you after 30 s without activity).")]
    public static Task<CallToolResult> Press(CursorSession s, double x, double y, string button = "left",
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            var p = s.ToScreen(x, y);
            return new PressGesture { X = p.X, Y = p.Y, Button = ParseButton(button) };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_release")]
    [Description("Release a button held with cursor_press, optionally after moving to a point.")]
    public static Task<CallToolResult> Release(CursorSession s, string button = "left", double? x = null, double? y = null,
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            if ((x is null) != (y is null)) throw new DaemonException(ErrorCodes.BadRequest, "Give both x and y, or neither.");
            var p = x is null ? (PointPx?)null : s.ToScreen(x.Value, y!.Value);
            return new ReleaseGesture { Button = ParseButton(button), X = p?.X, Y = p?.Y };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_scroll")]
    [Description("Scroll the wheel over a point. In Revit and most CAD views this zooms; hold ctrl or shift via modifiers to pan.")]
    public static Task<CallToolResult> Scroll(CursorSession s, double x, double y,
        [Description("Notches: positive scrolls up / zooms in, negative down.")] int dy = 0,
        [Description("Horizontal notches: positive = right.")] int dx = 0,
        string[]? modifiers = null,
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            var p = s.ToScreen(x, y);
            return new ScrollGesture { X = p.X, Y = p.Y, Dy = dy, Dx = dx, Modifiers = modifiers?.ToList() };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_hover")]
    [Description("Put the real pointer at a point and keep it there for a moment (tooltips, highlight previews, snap indicators). " +
                 "Use screenshot_after to see the result.")]
    public static Task<CallToolResult> Hover(CursorSession s, double x, double y,
        [Description("How long to stay, 0-10000 ms (default 600).")] int dwell_ms = 600,
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            var p = s.ToScreen(x, y);
            return new HoverGesture { X = p.X, Y = p.Y, DwellMs = dwell_ms };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_type")]
    [Description("Type text. The keyboard is shared by all agents, so give focus_x/focus_y: the field is clicked and the text typed " +
                 "as one uninterrupted action. Without them the text goes wherever keyboard focus happens to be.")]
    public static Task<CallToolResult> Type(CursorSession s, string text,
        double? focus_x = null, double? focus_y = null,
        [Description("true to send letters as real key presses, for keyboard shortcuts such as Revit's \"WA\" (wall).")] bool as_keys = false,
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            if ((focus_x is null) != (focus_y is null)) throw new DaemonException(ErrorCodes.BadRequest, "Give both focus_x and focus_y, or neither.");
            var f = focus_x is null ? (PointPx?)null : s.ToScreen(focus_x.Value, focus_y!.Value);
            return new TypeGesture { Text = text, FocusX = f?.X, FocusY = f?.Y, AsKeys = as_keys };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_keys")]
    [Description("Press a key or combination: \"enter\", \"esc\", \"ctrl+s\", \"ctrl+shift+plus\", \"alt\", \"f2\", \"delete\". " +
                 "Give focus_x/focus_y to click a target first in the same uninterrupted action.")]
    public static Task<CallToolResult> KeysTool(CursorSession s, string combo,
        [Description("Press it this many times (1-50).")] int repeat = 1,
        double? focus_x = null, double? focus_y = null,
        [Description(After)] bool screenshot_after = false, CancellationToken ct = default) =>
        Act(s, () =>
        {
            if ((focus_x is null) != (focus_y is null)) throw new DaemonException(ErrorCodes.BadRequest, "Give both focus_x and focus_y, or neither.");
            var f = focus_x is null ? (PointPx?)null : s.ToScreen(focus_x.Value, focus_y!.Value);
            return new KeysGesture { Combo = combo, Repeat = repeat, FocusX = f?.X, FocusY = f?.Y };
        }, screenshot_after, ct);

    [McpServerTool(Name = "cursor_sequence")]
    [Description("FASTEST way to do several things: run a list of steps in one call instead of one tool call each " +
                 "(e.g. click a field, type, press tab, type, press enter, then screenshot). Coordinates are in your latest screenshot. " +
                 "atomic (default true) runs the whole list without any other agent's input in between, but makes them wait until it ends: " +
                 "keep atomic sequences short (seconds). If a step fails, the steps after it are not run and the reply says which were done.")]
    public static Task<CallToolResult> Sequence(CursorSession s,
        [Description("Steps, each {action, ...}. action: click (x, y, button?, count?, modifiers?), double_click (x, y), " +
                     "right_click (x, y), drag (path [[x,y],...], button?, modifiers?), move (x, y), hover (x, y, dwell_ms?), " +
                     "scroll (x, y, dy?, dx?, modifiers?), type (text, focus_x?, focus_y?, as_keys?), keys (combo, repeat?, focus_x?, focus_y?), " +
                     "ui (element or x, y; ui_action?; value?: act on a control through the app itself, no pointer), " +
                     "wait (ms). Instead of x/y, click/hover/scroll/type/keys can name a control with element. 1-100 steps.")] SequenceStep[] steps,
        [Description("true (default): nothing interleaves; false: each step takes its turn with other agents.")] bool atomic = true,
        [Description("true: run all steps at the same time (only ui steps: fill many fields, tick many boxes at once).")] bool parallel = false,
        [Description(After)] bool screenshot_after = true,
        CancellationToken ct = default) =>
        Act(s, () => new SequenceGesture { Atomic = atomic, Parallel = parallel, Steps = steps.Select((st, i) => BuildStep(s, st, i)).ToList() }, screenshot_after, ct);

    public sealed class SequenceStep
    {
        public string Action { get; set; } = "";
        public double? X { get; set; }
        public double? Y { get; set; }
        public string? Button { get; set; }
        public int? Count { get; set; }
        public string[]? Modifiers { get; set; }
        public double[][]? Path { get; set; }
        public string? Text { get; set; }
        public double? FocusX { get; set; }
        public double? FocusY { get; set; }
        public bool? AsKeys { get; set; }
        public string? Combo { get; set; }
        public int? Repeat { get; set; }
        public int? Dy { get; set; }
        public int? Dx { get; set; }
        public int? DwellMs { get; set; }
        public int? Ms { get; set; }
        [Description("Instead of x/y: click/hover/scroll on this text, read on screen when the step runs.")]
        public string? TargetText { get; set; }
        [Description("Instead of x/y: on this remembered image (see remember_image).")]
        public string? TargetImage { get; set; }
        [Description("Which match, 1 = first (reading order).")]
        public int? TargetIndex { get; set; }
        [Description("For type/keys: click this text (or image) first, instead of focus_x/focus_y.")]
        public string? FocusText { get; set; }
        public string? FocusImage { get; set; }
        [Description("Instead of x/y: something described in words (\"the door tag nearest grid C4\", \"the red warning icon\"), " +
                     "found when the step runs by NVIDIA's vision (needs the NVIDIA layer). For type/keys: click it first.")]
        public string? TargetLooks { get; set; }
        [Description("A control, as the app describes it (see ui_tree / ui_find): {id} from a tree, or {name, role, automation_id, window, exact}. " +
                     "For action ui: the control to act on. For click/hover/scroll: aim at it (exact bounds, no reading). For type/keys: click it first.")]
        public Access.UiQuery? Element { get; set; }
        [Description("For action ui: click (default: press / tick / pick / open, whatever the control does), invoke, toggle, select, expand, " +
                     "collapse, set_value, set_range, focus, scroll_into_view.")]
        public string? UiAction { get; set; }
        [Description("For action ui: the text (set_value) or number (set_range).")]
        public string? Value { get; set; }
    }

    internal static Access.UiAction ParseUiAction(string? a) => (a ?? "click").Trim().ToLowerInvariant().Replace(" ", "_") switch
    {
        "click" or "" => Access.UiAction.Click,
        "invoke" or "press" => Access.UiAction.Invoke,
        "toggle" or "tick" or "check" => Access.UiAction.Toggle,
        "select" or "pick" => Access.UiAction.Select,
        "expand" or "open" => Access.UiAction.Expand,
        "collapse" or "close" => Access.UiAction.Collapse,
        "set_value" or "set_text" or "value" => Access.UiAction.SetValue,
        "set_range" or "set_number" => Access.UiAction.SetRange,
        "focus" => Access.UiAction.Focus,
        "scroll_into_view" or "show" => Access.UiAction.ScrollIntoView,
        _ => throw new DaemonException(ErrorCodes.BadRequest,
            $"'{a}' is not a ui action (click, invoke, toggle, select, expand, collapse, set_value, set_range, focus, scroll_into_view)."),
    };

    internal static Gesture BuildStep(CursorSession s, SequenceStep st, int index)
    {
        try
        {
            var isUi = st.Action.Trim().Equals("ui", StringComparison.OrdinalIgnoreCase);
            var aimsByElement = !isUi && st.Element is not null && st.Action.Trim().ToLowerInvariant() is not ("type" or "keys");
            var focusByElement = st.Element is not null && st.Action.Trim().ToLowerInvariant() is "type" or "keys";
            var typing = st.Action.Trim().ToLowerInvariant() is "type" or "keys";
            var looksAim = !typing ? st.TargetLooks : null;
            var looksFocus = typing ? st.TargetLooks : null;
            var target = st.TargetText is not null || st.TargetImage is not null || aimsByElement || looksAim is not null
                ? new Sight.Target { Text = st.TargetText, Image = st.TargetImage, Element = aimsByElement ? st.Element : null, Looks = looksAim, Occurrence = st.TargetIndex ?? 1 } : null;
            var focusTarget = st.FocusText is not null || st.FocusImage is not null || focusByElement || looksFocus is not null
                ? new Sight.Target { Text = st.FocusText, Image = st.FocusImage, Element = focusByElement ? st.Element : null, Looks = looksFocus, Occurrence = st.TargetIndex ?? 1 } : null;
            PointPx At()
            {
                if (target is not null) return default;
                if (st.X is null || st.Y is null) throw new DaemonException(ErrorCodes.BadRequest, "needs x and y (or target_text / target_image).");
                return s.ToScreen(st.X.Value, st.Y.Value);
            }
            PointPx? Focus()
            {
                if ((st.FocusX is null) != (st.FocusY is null)) throw new DaemonException(ErrorCodes.BadRequest, "give both focus_x and focus_y, or neither.");
                return st.FocusX is null ? null : s.ToScreen(st.FocusX.Value, st.FocusY!.Value);
            }
            var mods = st.Modifiers?.ToList();
            switch (st.Action.Trim().ToLowerInvariant())
            {
                case "click":
                case "double_click":
                case "right_click":
                {
                    var p = At();
                    var count = st.Action.StartsWith("double", StringComparison.OrdinalIgnoreCase) ? 2 : st.Count ?? 1;
                    var button = st.Action.StartsWith("right", StringComparison.OrdinalIgnoreCase) ? MouseButton.Right : ParseButton(st.Button ?? "left");
                    return new ClickGesture { X = p.X, Y = p.Y, Button = button, Count = count, Modifiers = mods, Target = target };
                }
                case "drag":
                    if (st.Path is null) throw new DaemonException(ErrorCodes.BadRequest, "needs path.");
                    return new DragGesture
                    {
                        Path = st.Path.Select(pt => pt.Length == 2
                            ? new[] { s.ToScreen(pt[0], pt[1]).X, s.ToScreen(pt[0], pt[1]).Y }
                            : throw new DaemonException(ErrorCodes.BadRequest, "each point is [x, y].")).ToList(),
                        Button = ParseButton(st.Button ?? "left"),
                        Modifiers = mods,
                    };
                case "move": { var p = At(); return new MoveGesture { X = p.X, Y = p.Y }; }
                case "hover": { var p = At(); return new HoverGesture { X = p.X, Y = p.Y, DwellMs = st.DwellMs ?? 300, Target = target }; }
                case "scroll": { var p = At(); return new ScrollGesture { X = p.X, Y = p.Y, Dy = st.Dy ?? 0, Dx = st.Dx ?? 0, Modifiers = mods, Target = target }; }
                case "type":
                {
                    var f = Focus();
                    return new TypeGesture { Text = st.Text ?? throw new DaemonException(ErrorCodes.BadRequest, "needs text."), FocusX = f?.X, FocusY = f?.Y, AsKeys = st.AsKeys ?? false, FocusTarget = focusTarget };
                }
                case "keys":
                {
                    var f = Focus();
                    return new KeysGesture { Combo = st.Combo ?? throw new DaemonException(ErrorCodes.BadRequest, "needs combo."), Repeat = st.Repeat ?? 1, FocusX = f?.X, FocusY = f?.Y, FocusTarget = focusTarget };
                }
                case "ui":
                {
                    PointPx? at = st.X is not null && st.Y is not null ? s.ToScreen(st.X.Value, st.Y.Value) : null;
                    if (st.Element is null && at is null) throw new DaemonException(ErrorCodes.BadRequest, "needs element (which control) or x and y.");
                    return new UiGesture { Element = st.Element, Occurrence = st.TargetIndex ?? 1, X = at?.X, Y = at?.Y, Action = ParseUiAction(st.UiAction), Value = st.Value };
                }
                case "wait":
                    return new WaitGesture { Ms = st.Ms ?? throw new DaemonException(ErrorCodes.BadRequest, "needs ms.") };
                default:
                    throw new DaemonException(ErrorCodes.BadRequest,
                        $"'{st.Action}' is not an action (click, double_click, right_click, drag, move, hover, scroll, type, keys, ui, wait).");
            }
        }
        catch (DaemonException ex)
        {
            throw new DaemonException(ex.Code, $"Step {index + 1} ({st.Action}): {ex.Message} Nothing was done.");
        }
    }

    [McpServerTool(Name = "cursor_status", ReadOnly = true)]
    [Description("Your cursor, the other agents' cursors (positions in your screenshot's coordinates), whether agents are paused, and the input backend.")]
    public static Task<CallToolResult> Status(CursorSession s, CancellationToken ct = default) =>
        Guard(s, async () =>
        {
            var list = await s.Daemon.CallAsync<ListResult>(Methods.List, null, ct);
            var sb = new StringBuilder();
            var h = s.Daemon.Hello!;
            sb.AppendLine($"Backend: {h.Backend} ({(h.DevicePerCursor ? "a separate virtual mouse per cursor" : "one shared pointer")}), up to {h.MaxCursors} cursors.");
            if (list.Paused is not null) sb.AppendLine($"PAUSED: {list.Paused}. Actions wait until a person resumes.");
            AppendCursors(sb, s, list.Cursors);
            return Text(sb.ToString());
        });

    // ------------------------------------------------------------------ plumbing

    public sealed class ListResult
    {
        public List<CursorInfo> Cursors { get; set; } = new();
        public string? Paused { get; set; }
    }

    internal static async Task<CallToolResult> Act(CursorSession s, Func<Gesture> build, bool screenshotAfter, CancellationToken ct) =>
        await Guard(s, async () =>
        {
            var gesture = build();
            var r = await s.Daemon.CallAsync<GestureResult>(Methods.Gesture, new GestureParams { Gesture = gesture }, ct);
            var where = s.Mapping is null ? r.Position.ToString() : Img(s.Mapping, r.Position);
            var text = $"Done: {r.Gesture} (screen) - cursor now at {where} in your screenshot" +
                       (r.Held != Buttons.None ? $", holding {r.Held}" : "") +
                       (r.WaitedMs > 250 ? $"; waited {r.WaitedMs} ms for other cursors" : "") + ".";
            if (!screenshotAfter) return Text(text);
            var shot = await TakeScreenshot(s, s.Monitor ?? 0, text, ct);
            return shot;
        });

    private static async Task<CallToolResult> TakeScreenshot(CursorSession s, int monitor, string? prefix, CancellationToken ct)
    {
        var shot = await s.Daemon.CallAsync<ScreenshotResult>(Methods.Screenshot, new ScreenshotParams { Monitor = monitor, Format = s.Format }, ct);
        s.Mapping = shot.Mapping;
        s.Monitor = monitor;
        var sb = new StringBuilder();
        if (prefix is not null) sb.AppendLine(prefix);
        var m = shot.Mapping;
        sb.AppendLine($"Screenshot of monitor {monitor} of {shot.Monitors.Count}: {m.ImageWidth} x {m.ImageHeight} px " +
                      $"(1 px = {m.Scale:0.###} screen px). Give coordinates in this image.");
        if (shot.Paused is not null) sb.AppendLine($"PAUSED: {shot.Paused}.");
        AppendCursors(sb, s, shot.Cursors);
        return Result(Convert.FromBase64String(shot.ImageBase64), shot.MimeType, sb.ToString());
    }

    private static void AppendCursors(StringBuilder sb, CursorSession s, List<CursorInfo> cursors)
    {
        var mine = s.Daemon.Cursor?.Id;
        foreach (var c in cursors)
        {
            var where = s.Mapping is null ? $"screen {c.Position}" : Img(s.Mapping, c.Position);
            sb.AppendLine($"{(c.Id == mine ? "YOU" : "other")}: '{c.Name}' ({c.Color}) at {where}" +
                          (c.Held != Buttons.None ? $", holding {c.Held}" : "") + (c.Acting ? ", acting now" : ""));
        }
    }

    private static string Img(ScreenMapping m, PointPx p)
    {
        var (x, y) = m.ToImage(p);
        return x < 0 || y < 0 || x >= m.ImageWidth || y >= m.ImageHeight ? "off this screenshot" : $"({x:0}, {y:0})";
    }

    internal static MouseButton ParseButton(string b) => b.Trim().ToLowerInvariant() switch
    {
        "left" or "" => MouseButton.Left,
        "right" => MouseButton.Right,
        "middle" => MouseButton.Middle,
        "x1" or "back" => MouseButton.X1,
        "x2" or "forward" => MouseButton.X2,
        _ => throw new DaemonException(ErrorCodes.BadRequest, $"'{b}' is not a button (left, right, middle, x1, x2)."),
    };

    private static async Task<CallToolResult> Guard(CursorSession s, Func<Task<CallToolResult>> body)
    {
        try
        {
            var result = await body();
            if (s.Daemon.Notice is { } notice)
            {
                s.Daemon.Notice = null;
                s.Mapping = null;
                result.Content.Insert(0, new TextContentBlock { Text = notice });
            }
            return result;
        }
        catch (DaemonException ex) { return Error($"{ex.Code}: {ex.Message}"); }
        catch (DaemonUnavailableException ex) { return Error(ex.Message); }
    }

    private static CallToolResult Result(byte[] image, string mimeType, string text) => new()
    {
        Content = new List<ContentBlock> { ImageContentBlock.FromBytes(image, mimeType), new TextContentBlock { Text = text } },
    };

    private static CallToolResult Text(string text) => new() { Content = new List<ContentBlock> { new TextContentBlock { Text = text } } };

    private static CallToolResult Error(string text) => new()
    {
        IsError = true,
        Content = new List<ContentBlock> { new TextContentBlock { Text = text } },
    };
}
