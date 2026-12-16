using System.Text.Json.Serialization;

namespace MultiCursor.Perception;

/// <summary>Something to wait for or react to. Regions are physical screen pixels; omitted = the whole screen.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ChangedCondition), "changed")]
[JsonDerivedType(typeof(StableCondition), "stable")]
[JsonDerivedType(typeof(UiCondition), "ui")]
[JsonDerivedType(typeof(SeenCondition), "seen")]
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

public static class UiKinds
{
    public const string WindowOpened = "window_opened", WindowClosed = "window_closed", Focus = "focus",
        MenuOpened = "menu_opened", MenuClosed = "menu_closed", Value = "value";
}

/// <summary>Text or a remembered image is on screen (or, with present = false, gone) - read locally, no brain turn.</summary>
public sealed class SeenCondition : WatchCondition
{
    public MultiCursor.Sight.Target Target { get; set; } = null!;
    public bool Present { get; set; } = true;
    public override string Describe => $"{Target.Describe} {(Present ? "on screen" : "gone")}";
}
