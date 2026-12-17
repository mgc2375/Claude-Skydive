using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeSkydive.Access;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>
/// The accessibility layer on macOS (AX). Calls go to each app's process, not through the cursor, so
/// hands use it at the same time; an app that does not answer within a second is skipped.
/// </summary>
internal sealed class MacAccessibility : IAccessibility
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    public Task<UiElement?> ElementAtAsync(PointPx p, UiAction? able, CancellationToken ct) => Run(() =>
    {
        var e = Element(Sd.AxAt(p.X, p.Y));
        if (e is null || able is null) return e;
        // The innermost control is often a label inside the button: walk out to the one that can.
        for (var i = 0; i < 6 && e is not null; i++)
        {
            if (able == UiAction.Click ? CanClick(e) : e.Actions.Contains(able.Value)) return e;
            if (e.Role == "window") break;
            e = Element(Sd.AxParent(e.Id));
        }
        return null;
    }, ct);

    public Task<IReadOnlyList<UiElement>> FindAllAsync(UiQuery q, RectPx? region, int max, CancellationToken ct) => Run<IReadOnlyList<UiElement>>(() =>
    {
        if (q.Id is not null)
        {
            // An id is a control already handed out: describe it again by its parent's view of it.
            var tree = Sd.AxTree(q.Id, null, 0, 1);
            return Nodes(tree).Select(n => n.Element).Take(1).ToList();
        }
        var query = new JsonObject
        {
            ["name"] = q.Name, ["role"] = q.Role is null ? null : UiQuery.Normalise(q.Role), ["automation_id"] = q.AutomationId,
            ["window"] = q.Window, ["exact"] = q.Exact,
            ["region"] = region is { } r ? new JsonArray(r.X, r.Y, r.Width, r.Height) : null,
        };
        var json = Sd.AxFind(query.ToJsonString(), Math.Max(1, max)) ?? throw new NotAccessibleException(Sd.LastError);
        return Parse(json).Where(q.Matches).Take(max).ToList();
    }, ct);

    public Task<UiTree> TreeAsync(UiQuery? root, RectPx? region, int depth, int max, CancellationToken ct) => Run(() =>
    {
        string? rootId = root?.Id, window = root?.Window;
        if (root is not null && root.Id is null && !root.IsEmpty)
        {
            var first = FindAllAsync(root, region, 1, ct).GetAwaiter().GetResult().FirstOrDefault()
                ?? throw new GestureException(ErrorCodes.Failed, $"no {root.Describe} on screen.");
            rootId = first.Id;
        }
        var json = Sd.AxTree(rootId, rootId is null ? window : null, depth, max) ?? throw new GestureException(ErrorCodes.Failed, Sd.LastError);
        var doc = JsonNode.Parse(json)!;
        var nodes = Nodes(json).Where(n => region is not { } r || n.Depth == 0 || n.Element.Bounds is { } b && Overlaps(r, b)).ToList();
        return new UiTree(nodes, doc["truncated"]?.GetValue<bool>() ?? false);
    }, ct);

    public Task<UiElement?> FocusedAsync(CancellationToken ct) => Run(() => Element(Sd.AxFocused()), ct);

    public Task<UiElement> DoAsync(UiElement e, UiAction action, string? value, CancellationToken ct) => Run(() =>
    {
        var json = Sd.AxDo(e.Id, UiElement.Wire(action), value) ?? throw new NotAccessibleException($"{e.Describe}: {Sd.LastError}.");
        var node = JsonNode.Parse(json)!;
        return node["gone"]?.GetValue<bool>() == true ? e : ElementOf(node);
    }, ct);

    // ------------------------------------------------------------------ plumbing

    private static async Task<T> Run<T>(Func<T> body, CancellationToken ct)
    {
        var work = Task.Run(body, ct);
        var done = await Task.WhenAny(work, Task.Delay(Patience, ct)).ConfigureAwait(false);
        if (done != work)
        {
            ct.ThrowIfCancellationRequested();
            _ = work.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            throw new GestureException(ErrorCodes.Failed, $"the app did not answer its accessibility layer within {Patience.TotalSeconds:0} s; nothing was done.");
        }
        return await work.ConfigureAwait(false);
    }

    private static bool CanClick(UiElement e) => e.Actions.Any(a => a is UiAction.Invoke or UiAction.Toggle or UiAction.Select or UiAction.Expand or UiAction.Collapse);

    private static bool Overlaps(RectPx a, RectPx b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static UiElement? Element(string? json) => json is null ? null : ElementOf(JsonNode.Parse(json)!);

    private static List<UiElement> Parse(string json) => JsonNode.Parse(json)!.AsArray().Select(n => ElementOf(n!)).ToList();

    private static List<UiNode> Nodes(string? json)
    {
        if (json is null) return new();
        var doc = JsonNode.Parse(json)!;
        return doc["nodes"]!.AsArray().Select(n => new UiNode(n!["d"]!.GetValue<int>(), ElementOf(n["e"]!))).ToList();
    }

    internal static UiElement ElementOf(JsonNode n)
    {
        string? S(string k) => n[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool? B(string k) => n[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        double? D(string k) => n[k] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        RectPx? bounds = n["bounds"] is JsonArray a && a.Count == 4
            ? new RectPx(a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), a[2]!.GetValue<int>(), a[3]!.GetValue<int>()) : null;
        var actions = (n["actions"] as JsonArray)?.Select(x => x!.GetValue<string>()).Select(Action).Where(x => x is not null).Select(x => x!.Value).ToList()
                      ?? new List<UiAction>();
        return new UiElement
        {
            Id = S("id") ?? "", Name = S("name"), Role = S("role"), AutomationId = S("automation_id"), Window = S("window"),
            Bounds = bounds, Value = S("value"), Actions = actions,
            Enabled = B("enabled") ?? true, Focused = B("focused") ?? false, ReadOnly = B("read_only") ?? false,
            Toggled = B("toggled"), Selected = B("selected"), Expanded = B("expanded"), Min = D("min"), Max = D("max"),
        };
    }

    private static UiAction? Action(string s) => s switch
    {
        "invoke" => UiAction.Invoke, "toggle" => UiAction.Toggle, "select" => UiAction.Select, "expand" => UiAction.Expand,
        "collapse" => UiAction.Collapse, "set_value" => UiAction.SetValue, "set_range" => UiAction.SetRange,
        "focus" => UiAction.Focus, "scroll_into_view" => UiAction.ScrollIntoView, _ => null,
    };
}
