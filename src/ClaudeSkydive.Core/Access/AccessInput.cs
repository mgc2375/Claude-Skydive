using System.Globalization;

namespace ClaudeSkydive.Access;

/// <summary>
/// Runs controls through the accessibility layer: ui gestures, and the clicks and typing that can
/// be done that way (a left click on a button, a toggle, a list item; typing into a text field).
/// Nothing here touches the pointer or keyboard, so every hand can do this at the same time.
/// </summary>
public sealed class AccessInput
{
    public IAccessibility Reader { get; }

    public AccessInput(IAccessibility reader) => Reader = reader;

    /// <summary>The ui gesture a pointer/keyboard gesture means, when there is one.</summary>
    public static UiGesture? Translate(Gesture g) => g switch
    {
        UiGesture u => u,
        ClickGesture { Button: MouseButton.Left, Count: 1, Modifiers: null or { Count: 0 } } c => c.Target?.Element is { } q
            ? new UiGesture { Element = q, Occurrence = c.Target.Occurrence, Region = c.Target.Region, Action = UiAction.Click }
            : c.Target is null ? new UiGesture { X = c.X, Y = c.Y, Action = UiAction.Click } : null,
        TypeGesture { AsKeys: false } t when t.FocusTarget?.Element is { } q =>
            new UiGesture { Element = q, Occurrence = t.FocusTarget.Occurrence, Region = t.FocusTarget.Region, Action = UiAction.SetValue, Value = t.Text, Append = true },
        TypeGesture { AsKeys: false, FocusX: { } x, FocusY: { } y, FocusTarget: null } t =>
            new UiGesture { X = x, Y = y, Action = UiAction.SetValue, Value = t.Text, Append = true },
        _ => null,
    };

    public async Task<UiElement> FindAsync(UiGesture g, CancellationToken ct)
    {
        if (g.Element is { } q)
        {
            if (q.IsEmpty) throw new GestureException(ErrorCodes.BadRequest, "say which control: id, name, role or automation_id.");
            var region = g.Region is { Length: 4 } r ? new RectPx(r[0], r[1], r[2], r[3]) : (RectPx?)null;
            var occurrence = Math.Max(1, g.Occurrence);
            var all = await Reader.FindAllAsync(q, region, Math.Max(occurrence, 50), ct).ConfigureAwait(false);
            if (all.Count < occurrence)
                throw new GestureException(ErrorCodes.Failed, all.Count == 0
                    ? $"no {q.Describe} on screen; nothing was done."
                    : $"only {all.Count} of {q.Describe} on screen; nothing was done.");
            return all[occurrence - 1];
        }
        if (g.X is { } x && g.Y is { } y)
        {
            var able = g.Action == UiAction.Click ? (UiAction?)null : g.Action;
            return await Reader.ElementAtAsync(new PointPx(x, y), able ?? UiAction.Click, ct).ConfigureAwait(false)
                ?? throw new NotAccessibleException($"no control at ({x}, {y}) that can {UiElement.Wire(g.Action)}.");
        }
        throw new GestureException(ErrorCodes.BadRequest, "a ui action needs element (which control) or x and y.");
    }

    /// <summary>Find the control and do the action. Returns the control afterwards.</summary>
    public async Task<UiElement> RunAsync(UiGesture g, CancellationToken ct)
    {
        var e = await FindAsync(g, ct).ConfigureAwait(false);
        if (!e.Enabled) throw new NotAccessibleException($"{e.Describe} is disabled.");
        var action = g.Action == UiAction.Click ? ClickMeans(e) : g.Action;
        if (action is not UiAction.Focus && !e.Actions.Contains(action))
            throw new NotAccessibleException($"{e.Describe} cannot {UiElement.Wire(action)} (it can: {(e.Actions.Count == 0 ? "nothing" : string.Join(", ", e.Actions.Select(UiElement.Wire)))}).");
        var value = g.Value;
        switch (action)
        {
            case UiAction.SetValue:
                if (value is null) throw new GestureException(ErrorCodes.BadRequest, "set_value needs value.");
                if (e.ReadOnly) throw new NotAccessibleException($"{e.Describe} is read-only.");
                if (g.Append && e.Value is { Length: > 0 } old && old != "(hidden)") value = old + value;
                break;
            case UiAction.SetRange:
                if (value is null || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                    throw new GestureException(ErrorCodes.BadRequest, "set_range needs a number as value.");
                if (e.Min is { } min && n < min || e.Max is { } max && n > max)
                    throw new GestureException(ErrorCodes.BadRequest, $"{n} is outside {e.Describe}'s range {e.Min}-{e.Max}.");
                break;
        }
        return await Reader.DoAsync(e, action, value, ct).ConfigureAwait(false);
    }

    /// <summary>What a plain click does to this control: press a button, tick a box, pick an item, open a node.</summary>
    public static UiAction ClickMeans(UiElement e)
    {
        foreach (var a in new[] { UiAction.Invoke, UiAction.Toggle, UiAction.Select })
            if (e.Actions.Contains(a)) return a;
        if (e.Actions.Contains(UiAction.Expand) && e.Expanded != true) return UiAction.Expand;
        if (e.Actions.Contains(UiAction.Collapse) && e.Expanded == true) return UiAction.Collapse;
        throw new NotAccessibleException($"{e.Describe} cannot be clicked through accessibility.");
    }
}
