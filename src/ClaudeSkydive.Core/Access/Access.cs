using System.Text;
using System.Text.Json.Serialization;

namespace ClaudeSkydive.Access;

/// <summary>
/// What an app's own accessibility layer (Windows: UI Automation) can do to a control without any
/// pointer or keyboard: press it, tick it, pick it, open or close it, set its text or its number.
/// "click" means whichever of press / tick / pick / open the control supports.
/// </summary>
public enum UiAction { Click, Invoke, Toggle, Select, Expand, Collapse, SetValue, SetRange, Focus, ScrollIntoView }

/// <summary>A control as the app describes it. Positions are physical screen pixels.</summary>
public sealed record UiElement
{
    /// <summary>Stable while the control exists; refers back to it in later calls.</summary>
    public string Id { get; init; } = "";
    public string? Name { get; init; }
    /// <summary>button, edit, check_box, combo_box, list_item, tree_item, menu_item, tab_item, text, window, ...</summary>
    public string? Role { get; init; }
    public string? AutomationId { get; init; }
    public string? Window { get; init; }
    public RectPx? Bounds { get; init; }
    /// <summary>Its text or number, when it has one ("(hidden)" for passwords).</summary>
    public string? Value { get; init; }
    public IReadOnlyList<UiAction> Actions { get; init; } = Array.Empty<UiAction>();
    public bool Enabled { get; init; } = true;
    public bool Focused { get; init; }
    public bool ReadOnly { get; init; }
    public bool? Toggled { get; init; }
    public bool? Selected { get; init; }
    public bool? Expanded { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }

    [JsonIgnore] public PointPx? Center => Bounds is { } b ? new PointPx(b.X + b.Width / 2, b.Y + b.Height / 2) : null;

    [JsonIgnore]
    public string Describe => $"{Role ?? "control"}" + (Name is not null ? $" '{Name}'" : AutomationId is not null ? $" #{AutomationId}" : "");

    /// <summary>One compact line, for brains reading a tree.</summary>
    public string Line()
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(Id).Append("] ").Append(Role ?? "control");
        if (Name is not null) sb.Append(" \"").Append(Name).Append('"');
        if (AutomationId is not null) sb.Append(" #").Append(AutomationId);
        if (Value is { Length: > 0 } v) sb.Append(" = \"").Append(v.Length > 60 ? v[..60] + "..." : v).Append('"');
        if (Toggled is { } t) sb.Append(t ? " [on]" : " [off]");
        if (Selected == true) sb.Append(" [selected]");
        if (Expanded is { } e) sb.Append(e ? " [open]" : " [closed]");
        if (!Enabled) sb.Append(" [disabled]");
        if (Focused) sb.Append(" [focus]");
        if (Actions.Count > 0) sb.Append(" (").Append(string.Join(", ", Actions.Select(a => Wire(a)))).Append(')');
        if (Bounds is { } b) sb.Append(" @ ").Append(b.X).Append(',').Append(b.Y).Append(' ').Append(b.Width).Append('x').Append(b.Height);
        return sb.ToString();
    }

    public static string Wire(UiAction a) => a switch
    {
        UiAction.SetValue => "set_value",
        UiAction.SetRange => "set_range",
        UiAction.ScrollIntoView => "scroll_into_view",
        _ => a.ToString().ToLowerInvariant(),
    };
}

/// <summary>Which controls: every given field must match. Name and window match as case-insensitive "contains" unless exact.</summary>
public sealed class UiQuery
{
    /// <summary>An id from an earlier tree or find: that exact control.</summary>
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? AutomationId { get; set; }
    /// <summary>Only inside the top-level window whose title contains this.</summary>
    public string? Window { get; set; }
    /// <summary>Name must equal (ignoring case) rather than contain.</summary>
    public bool Exact { get; set; }

    [JsonIgnore]
    public string Describe =>
        Id is not null ? $"control [{Id}]" :
        $"{Role ?? "control"}" + (Name is not null ? $" '{Name}'" : "") + (AutomationId is not null ? $" #{AutomationId}" : "") +
        (Window is not null ? $" in '{Window}'" : "");

    [JsonIgnore] public bool IsEmpty => Id is null && Name is null && Role is null && AutomationId is null;

    public bool Matches(UiElement e)
    {
        if (Id is not null) return e.Id == Id;
        if (Role is not null && !string.Equals(Normalise(Role), e.Role, StringComparison.OrdinalIgnoreCase)) return false;
        if (AutomationId is not null && !string.Equals(AutomationId, e.AutomationId, StringComparison.OrdinalIgnoreCase)) return false;
        if (Name is not null)
        {
            if (e.Name is null) return false;
            if (Exact ? !e.Name.Trim().Equals(Name.Trim(), StringComparison.OrdinalIgnoreCase)
                      : !e.Name.Contains(Name.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (Window is not null && (e.Window is null || !e.Window.Contains(Window, StringComparison.OrdinalIgnoreCase))) return false;
        return true;
    }

    /// <summary>"Check Box", "checkbox", "CheckBox" → check_box: roles as the reader reports them.</summary>
    public static string Normalise(string role)
    {
        var r = role.Trim().Replace(" ", "_").Replace("-", "_");
        var sb = new StringBuilder();
        for (var i = 0; i < r.Length; i++)
        {
            var ch = r[i];
            if (char.IsUpper(ch) && i > 0 && r[i - 1] != '_' && !char.IsUpper(r[i - 1])) sb.Append('_');
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString() switch
        {
            "checkbox" => "check_box",
            "combobox" => "combo_box",
            "listitem" => "list_item",
            "treeitem" => "tree_item",
            "menuitem" => "menu_item",
            "tabitem" => "tab_item",
            "textbox" or "text_box" or "field" or "input" => "edit",
            "radiobutton" => "radio_button",
            "dataitem" => "data_item",
            var s => s,
        };
    }
}

/// <summary>Part of the control tree, depth first; Depth 0 is the root asked for.</summary>
public sealed record UiNode(int Depth, UiElement Element);

public sealed record UiTree(IReadOnlyList<UiNode> Nodes, bool Truncated)
{
    public string Render()
    {
        var sb = new StringBuilder();
        foreach (var n in Nodes) sb.Append(' ', n.Depth * 2).AppendLine(n.Element.Line());
        if (Truncated) sb.AppendLine("... (more controls; ask for a smaller window, region or depth)");
        return sb.ToString();
    }
}

/// <summary>The control does not offer what was asked (no such pattern, read-only, disabled), so nothing was done.</summary>
public sealed class NotAccessibleException : Exception
{
    public NotAccessibleException(string message) : base(message) { }
}

/// <summary>
/// An app's accessibility layer. Calls go to the app's own process, not through the input queue or
/// the shared cursor, so any number can run at once.
/// </summary>
public interface IAccessibility
{
    /// <summary>The control at a point: the innermost one, or the nearest one around it that can do <paramref name="able"/>.</summary>
    Task<UiElement?> ElementAtAsync(PointPx p, UiAction? able, CancellationToken ct);

    /// <summary>Controls matching the query, in reading order (top to bottom, left to right), at most max.</summary>
    Task<IReadOnlyList<UiElement>> FindAllAsync(UiQuery q, RectPx? region, int max, CancellationToken ct);

    /// <summary>The control tree under the first match of root (or the foreground window), to the given depth.</summary>
    Task<UiTree> TreeAsync(UiQuery? root, RectPx? region, int depth, int max, CancellationToken ct);

    Task<UiElement?> FocusedAsync(CancellationToken ct);

    /// <summary>Do it. Returns the control as it is afterwards. Throws NotAccessibleException when the control cannot.</summary>
    Task<UiElement> DoAsync(UiElement e, UiAction action, string? value, CancellationToken ct);
}
