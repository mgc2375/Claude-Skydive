using System.Text.Json.Serialization;

namespace ClaudeSkydive.Perception;

/// <summary>Something to wait for or react to. Regions are physical screen pixels; omitted = the whole screen.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ChangedCondition), "changed")]
[JsonDerivedType(typeof(StableCondition), "stable")]
[JsonDerivedType(typeof(UiCondition), "ui")]
[JsonDerivedType(typeof(SeenCondition), "seen")]
[JsonDerivedType(typeof(ControlCondition), "control")]
[JsonDerivedType(typeof(LooksCondition), "looks")]
[JsonDerivedType(typeof(SaidCondition), "said")]
public abstract class WatchCondition
{
    [JsonIgnore] public abstract string Describe { get; }
}

/// <summary>Anything in the region changes after the watch starts.</summary>
public sealed class ChangedCondition : WatchCondition
{
    public int[]? Region { get; set; }
    public override string Describe => $"change in {RegionText(Region)}";
    internal static string RegionText(int[]? r) => r is { Length: 4 } ? $"[{r[0]}, {r[1]}, {r[2]} x {r[3]}]" : "the screen";
}

/// <summary>Nothing in the region has changed for <see cref="Ms"/> (the app has settled).</summary>
public sealed class StableCondition : WatchCondition
{
    public int[]? Region { get; set; }
    public int Ms { get; set; } = 300;
    public override string Describe => $"{ChangedCondition.RegionText(Region)} still for {Ms} ms";
}

/// <summary>A Windows UI Automation event: a window or menu opening, focus moving, a value changing.</summary>
public sealed class UiCondition : WatchCondition
{
    /// <summary>window_opened, window_closed, focus, menu_opened, menu_closed, value, or omitted for any.</summary>
    public string? Kind { get; set; }
    /// <summary>Case-insensitive substring of the element's name.</summary>
    public string? NameContains { get; set; }
    /// <summary>e.g. Button, Window, Edit, MenuItem, ListItem.</summary>
    public string? ControlType { get; set; }
    /// <summary>Case-insensitive substring of the top-level window's title.</summary>
    public string? WindowContains { get; set; }
    /// <summary>For value events: substring of the new value.</summary>
    public string? ValueContains { get; set; }

    public override string Describe =>
        $"UI {Kind ?? "event"}" + (NameContains is null ? "" : $" named ~'{NameContains}'") +
        (ControlType is null ? "" : $" ({ControlType})") + (WindowContains is null ? "" : $" in window ~'{WindowContains}'") +
        (ValueContains is null ? "" : $" with value ~'{ValueContains}'");

    public bool Matches(PerceptionEvent e) =>
        e.Ui is { } ui &&
        (Kind is null || string.Equals(Kind, e.Kind, StringComparison.OrdinalIgnoreCase)) &&
        Has(ui.Name, NameContains) && Has(ui.Window, WindowContains) && Has(ui.Value, ValueContains) &&
        (ControlType is null || string.Equals(ControlType, ui.ControlType, StringComparison.OrdinalIgnoreCase));

    private static bool Has(string? text, string? wanted) =>
        wanted is null || (text ?? "").Contains(wanted, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The person spoke an instruction to Claude ("Claude, ..." with the talk key held), optionally containing some words.</summary>
public sealed class SaidCondition : WatchCondition
{
    public string? TextContains { get; set; }
    public override string Describe => "the person said something to Claude" + (TextContains is null ? "" : $" containing '{TextContains}'");
    public bool Matches(PerceptionEvent e) =>
        e.Kind == PerceptionEvent.Said && (TextContains is null || e.Text.Contains(TextContains, StringComparison.OrdinalIgnoreCase));
}

public static class UiKinds
{
    public const string WindowOpened = "window_opened", WindowClosed = "window_closed", Focus = "focus",
        MenuOpened = "menu_opened", MenuClosed = "menu_closed", Value = "value";
}

/// <summary>Text or a remembered image is on screen (or, with present = false, gone) - read locally, no brain turn.</summary>
public sealed class SeenCondition : WatchCondition
{
    public ClaudeSkydive.Sight.Target Target { get; set; } = null!;
    public bool Present { get; set; } = true;
    public override string Describe => $"{Target.Describe} {(Present ? "on screen" : "gone")}";
}

/// <summary>
/// A control, as the app describes it, is in a given state: there (or gone), enabled, holding a
/// value, ticked, selected, open. Asked of the app directly, so it sees what pixels cannot (a value
/// on a hidden tab, a button that only looks enabled).
/// </summary>
public sealed class ControlCondition : WatchCondition
{
    public ClaudeSkydive.Access.UiQuery Element { get; set; } = new();
    public int[]? Region { get; set; }
    /// <summary>False: wait until no such control exists.</summary>
    public bool Present { get; set; } = true;
    public bool? Enabled { get; set; }
    public string? ValueContains { get; set; }
    public string? ValueEquals { get; set; }
    public bool? Toggled { get; set; }
    public bool? Selected { get; set; }
    public bool? Expanded { get; set; }

    public override string Describe =>
        Element.Describe + (!Present ? " gone" :
            string.Concat(
                Enabled is { } e ? (e ? " enabled" : " disabled") : "",
                ValueEquals is not null ? $" = '{ValueEquals}'" : "",
                ValueContains is not null ? $" value ~'{ValueContains}'" : "",
                Toggled is { } t ? (t ? " ticked" : " unticked") : "",
                Selected == true ? " selected" : Selected == false ? " not selected" : "",
                Expanded is { } x ? (x ? " open" : " closed") : "") is { Length: > 0 } st ? st : " present");

    /// <summary>Does this control (one of the matches) satisfy the state?</summary>
    public bool StateHolds(ClaudeSkydive.Access.UiElement e) =>
        (Enabled is null || e.Enabled == Enabled) &&
        (ValueEquals is null || string.Equals((e.Value ?? "").Trim(), ValueEquals.Trim(), StringComparison.OrdinalIgnoreCase)) &&
        (ValueContains is null || (e.Value ?? "").Contains(ValueContains, StringComparison.OrdinalIgnoreCase)) &&
        (Toggled is null || e.Toggled == Toggled) &&
        (Selected is null || (e.Selected ?? false) == Selected) &&
        (Expanded is null || e.Expanded == Expanded);
}

/// <summary>
/// A statement about the screen is true ("the door now shows FD30S", "the export finished"), judged
/// by NVIDIA's check model. Asked again only when its area changed, at most every 1.5 s.
/// </summary>
public sealed class LooksCondition : WatchCondition
{
    public string Statement { get; set; } = "";
    public int[]? Region { get; set; }
    public override string Describe => $"looks like: {Statement}";
}
