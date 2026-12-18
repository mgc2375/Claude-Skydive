using System.Text.Json.Serialization;

namespace ClaudeSkydive;

public enum MouseButton { Left, Right, Middle, X1, X2 }

[Flags]
public enum Buttons { None = 0, Left = 1, Right = 2, Middle = 4, X1 = 8, X2 = 16 }

public static class ButtonsExt
{
    public static Buttons ToFlag(this MouseButton b) => b switch
    {
        MouseButton.Left => Buttons.Left,
        MouseButton.Right => Buttons.Right,
        MouseButton.Middle => Buttons.Middle,
        MouseButton.X1 => Buttons.X1,
        _ => Buttons.X2,
    };
}

/// <summary>
/// One thing a cursor does. Everything except <see cref="MoveGesture"/> runs as an atomic unit on the
/// shared input stream: no other cursor's input is interleaved inside it. Coordinates are physical
/// screen pixels on the virtual desktop.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(MoveGesture), "move")]
[JsonDerivedType(typeof(ClickGesture), "click")]
[JsonDerivedType(typeof(PressGesture), "press")]
[JsonDerivedType(typeof(ReleaseGesture), "release")]
[JsonDerivedType(typeof(DragGesture), "drag")]
[JsonDerivedType(typeof(ScrollGesture), "scroll")]
[JsonDerivedType(typeof(HoverGesture), "hover")]
[JsonDerivedType(typeof(TypeGesture), "type")]
[JsonDerivedType(typeof(KeysGesture), "keys")]
[JsonDerivedType(typeof(WaitGesture), "wait")]
[JsonDerivedType(typeof(SequenceGesture), "sequence")]
[JsonDerivedType(typeof(UiGesture), "ui")]
public abstract class Gesture
{
    /// <summary>False for gestures that only move the cursor's own on-screen marker.</summary>
    [JsonIgnore] public virtual bool UsesInput => true;
    [JsonIgnore] public abstract string Describe { get; }
}

/// <summary>Moves this cursor's marker only. The system pointer is not touched until the cursor acts.</summary>
public sealed class MoveGesture : Gesture
{
    public int X { get; set; }
    public int Y { get; set; }
    public override bool UsesInput => false;
    public override string Describe => $"move to ({X}, {Y})";
}

public sealed class ClickGesture : Gesture
{
    public int X { get; set; }
    public int Y { get; set; }
    /// <summary>Click on text or a remembered image instead of X/Y; found on screen when the click runs.</summary>
    public Sight.Target? Target { get; set; }
    public MouseButton Button { get; set; } = MouseButton.Left;
    /// <summary>1 = click, 2 = double click, 3 = triple click.</summary>
    public int Count { get; set; } = 1;
    /// <summary>Modifier keys held during the click, e.g. ["ctrl"].</summary>
    public List<string>? Modifiers { get; set; }
    public override string Describe => $"{(Count == 2 ? "double-" : Count == 3 ? "triple-" : "")}{Button.ToString().ToLowerInvariant()} click at ({X}, {Y})";
}

/// <summary>Press and hold a button. While held, this cursor owns the input stream until <see cref="ReleaseGesture"/>.</summary>
public sealed class PressGesture : Gesture
{
    public int X { get; set; }
    public int Y { get; set; }
    public MouseButton Button { get; set; } = MouseButton.Left;
    public override string Describe => $"press {Button.ToString().ToLowerInvariant()} at ({X}, {Y})";
}

public sealed class ReleaseGesture : Gesture
{
    public MouseButton Button { get; set; } = MouseButton.Left;
    /// <summary>Where to release; omitted = where the pointer is.</summary>
    public int? X { get; set; }
    public int? Y { get; set; }
    public override string Describe => $"release {Button.ToString().ToLowerInvariant()}" + (X is null ? "" : $" at ({X}, {Y})");
}

/// <summary>Press at the first point, move through the rest, release at the last: one atomic gesture.</summary>
public sealed class DragGesture : Gesture
{
    public List<int[]> Path { get; set; } = new();
    public MouseButton Button { get; set; } = MouseButton.Left;
    public List<string>? Modifiers { get; set; }
    /// <summary>Start / end the drag on text or a remembered image (replacing the path's first / last point).</summary>
    public Sight.Target? From { get; set; }
    public Sight.Target? To { get; set; }
    public override string Describe => $"drag {Button.ToString().ToLowerInvariant()} through {Path.Count} point(s)";
}

public sealed class ScrollGesture : Gesture
{
    public int X { get; set; }
    public int Y { get; set; }
    public Sight.Target? Target { get; set; }
    /// <summary>Wheel notches: positive = away from the user (up).</summary>
    public int Dy { get; set; }
    /// <summary>Horizontal notches: positive = right.</summary>
    public int Dx { get; set; }
    /// <summary>Smooth scrolling in pixels, instead of notches: positive = the content moves down / right, as under a finger.</summary>
    public int PixelY { get; set; }
    public int PixelX { get; set; }
    public List<string>? Modifiers { get; set; }
    public override string Describe => PixelX != 0 || PixelY != 0 ? $"scroll {PixelY} / {PixelX} px at ({X}, {Y})" : $"scroll {Dy} / {Dx} at ({X}, {Y})";
}

/// <summary>Put the system pointer at a point and keep it there (tooltips, hover highlights, snapping previews).</summary>
public sealed class HoverGesture : Gesture
{
    public int X { get; set; }
    public int Y { get; set; }
    public Sight.Target? Target { get; set; }
    public int DwellMs { get; set; } = 500;
    public override string Describe => $"hover at ({X}, {Y}) for {DwellMs} ms";
}

/// <summary>
/// Type text. Keyboard focus is shared, so give focus_x/focus_y to click the field first in the
/// same atomic gesture; otherwise the text goes wherever focus is.
/// </summary>
public sealed class TypeGesture : Gesture
{
    public string Text { get; set; } = "";
    public int? FocusX { get; set; }
    public int? FocusY { get; set; }
    /// <summary>Click this text or image first, instead of focus_x/focus_y.</summary>
    public Sight.Target? FocusTarget { get; set; }
    /// <summary>Send letters and digits as real key presses instead of Unicode characters (for keyboard shortcuts such as Revit's "WA").</summary>
    public bool AsKeys { get; set; }
    public override string Describe => $"type {Text.Length} character(s)" + (FocusX is null ? "" : $" into ({FocusX}, {FocusY})");
}

public sealed class KeysGesture : Gesture
{
    /// <summary>e.g. "ctrl+s", "enter", "esc", "alt+f4", "ctrl+shift+plus".</summary>
    public string Combo { get; set; } = "";
    public int Repeat { get; set; } = 1;
    public int? FocusX { get; set; }
    public int? FocusY { get; set; }
    public Sight.Target? FocusTarget { get; set; }
    public override string Describe => $"press {Combo}" + (Repeat > 1 ? $" x{Repeat}" : "");
}

/// <summary>Pause inside a sequence (let a dialog open, a view regenerate). Only valid as a sequence step.</summary>
public sealed class WaitGesture : Gesture
{
    public int Ms { get; set; }
    public override string Describe => $"wait {Ms} ms";
}

/// <summary>
/// Several steps in one request, to save round trips. Atomic (default): the whole sequence runs as one
/// uninterrupted unit, which is fastest for this cursor but makes other cursors wait until it ends.
/// Not atomic: each step takes its turn like a separate request.
/// </summary>
public sealed class SequenceGesture : Gesture
{
    public List<Gesture> Steps { get; set; } = new();
    public bool Atomic { get; set; } = true;
    /// <summary>All steps at the same time: only for ui steps (they need no pointer, so they cannot collide).</summary>
    public bool Parallel { get; set; }
    public override string Describe => Parallel ? $"{Steps.Count} control action(s) at once" : $"{(Atomic ? "atomic " : "")}sequence of {Steps.Count} step(s)";
}

/// <summary>
/// Act on a control through the app's accessibility layer instead of the pointer: press a button,
/// tick a box, pick a list item, open a tree node, set a field's text or a slider's number. Needs no
/// pointer, no keyboard focus and no turn, so every hand can do this at once; the app does exactly
/// what the control's own code does when used. The control is found by element (name, role, id)
/// or as the one at x, y.
/// </summary>
public sealed class UiGesture : Gesture
{
    public Access.UiQuery? Element { get; set; }
    /// <summary>Which match, 1 = first in reading order.</summary>
    public int Occurrence { get; set; } = 1;
    /// <summary>[x, y, width, height]: only controls inside.</summary>
    public int[]? Region { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public Access.UiAction Action { get; set; } = Access.UiAction.Click;
    /// <summary>Text for set_value, a number for set_range.</summary>
    public string? Value { get; set; }
    /// <summary>set_value adds to the end of what is there (as typing would) instead of replacing it.</summary>
    public bool Append { get; set; }
    public override string Describe =>
        $"{Access.UiElement.Wire(Action)} {(Element is not null ? Element.Describe : $"the control at ({X}, {Y})")}" +
        (Value is not null && Action is Access.UiAction.SetValue or Access.UiAction.SetRange ? $" to '{(Value.Length > 40 ? Value[..40] + "..." : Value)}'" : "");
}
