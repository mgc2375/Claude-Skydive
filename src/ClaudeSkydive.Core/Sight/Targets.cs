namespace ClaudeSkydive.Sight;

/// <summary>Turns targets in a gesture into points, at the moment the gesture runs.</summary>
public static class Targets
{
    public static bool Has(Gesture g) => g switch
    {
        ClickGesture c => c.Target is not null,
        HoverGesture h => h.Target is not null,
        ScrollGesture s => s.Target is not null,
        TypeGesture t => t.FocusTarget is not null,
        KeysGesture k => k.FocusTarget is not null,
        DragGesture d => d.From is not null || d.To is not null,
        SequenceGesture q => q.Steps.Any(Has),
        _ => false,
    };

    /// <summary>A copy of the gesture with every target replaced by where it is on screen now (sequences: their own steps are resolved as they run).</summary>
    public static async Task<Gesture> ResolveAsync(Gesture g, Finder finder, CancellationToken ct)
    {
        async Task<PointPx> At(Target t) => (await finder.FindAsync(t, ct).ConfigureAwait(false)).Center;
        switch (g)
        {
            case ClickGesture { Target: { } t } c:
            {
                var p = await At(t).ConfigureAwait(false);
                return new ClickGesture { X = p.X, Y = p.Y, Button = c.Button, Count = c.Count, Modifiers = c.Modifiers };
            }
            case HoverGesture { Target: { } t } h:
            {
                var p = await At(t).ConfigureAwait(false);
                return new HoverGesture { X = p.X, Y = p.Y, DwellMs = h.DwellMs };
            }
            case ScrollGesture { Target: { } t } s:
            {
                var p = await At(t).ConfigureAwait(false);
                return new ScrollGesture { X = p.X, Y = p.Y, Dx = s.Dx, Dy = s.Dy, Modifiers = s.Modifiers };
            }
            case TypeGesture { FocusTarget: { } t } ty:
            {
                var p = await At(t).ConfigureAwait(false);
                return new TypeGesture { Text = ty.Text, FocusX = p.X, FocusY = p.Y, AsKeys = ty.AsKeys };
            }
            case KeysGesture { FocusTarget: { } t } k:
            {
                var p = await At(t).ConfigureAwait(false);
                return new KeysGesture { Combo = k.Combo, Repeat = k.Repeat, FocusX = p.X, FocusY = p.Y };
            }
            case DragGesture d when d.From is not null || d.To is not null:
            {
                var path = d.Path.Select(p => p.ToArray()).ToList();
                if (d.From is { } from) { var p = await At(from).ConfigureAwait(false); Put(path, 0, p); }
                if (d.To is { } to) { var p = await At(to).ConfigureAwait(false); Put(path, -1, p); }
                if (path.Count < 2) throw new GestureException(ErrorCodes.BadRequest, "a drag needs a start and an end.");
                return new DragGesture { Path = path, Button = d.Button, Modifiers = d.Modifiers };
            }
            default:
                return g;
        }
    }

    private static void Put(List<int[]> path, int index, PointPx p)
    {
        if (index == 0) { if (path.Count == 0) path.Add(new[] { p.X, p.Y }); else path[0] = new[] { p.X, p.Y }; }
        else if (path.Count < 2) path.Add(new[] { p.X, p.Y });
        else path[^1] = new[] { p.X, p.Y };
    }
}
