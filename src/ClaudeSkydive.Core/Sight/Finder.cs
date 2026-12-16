using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Sight;

/// <summary>
/// Finds targets on screen locally: text through the OCR engine, images through template matching.
/// Reading text is the expensive part, so a region's text is cached and only read again after the
/// eyes saw that region change.
/// </summary>
public sealed class Finder
{
    private readonly IScreenReader _screen;
    private readonly ITextReader? _ocr;
    private readonly PerceptionHub? _eyes;
    private readonly Func<RectPx> _primary;
    private readonly Dictionary<string, Template> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<RectPx, (DateTime ReadAt, IReadOnlyList<TextHit> Hits)> _textCache = new();
    private readonly object _gate = new();

    public Finder(IScreenReader screen, ITextReader? ocr, PerceptionHub? eyes, Func<RectPx> primaryMonitor)
    {
        _screen = screen; _ocr = ocr; _eyes = eyes; _primary = primaryMonitor;
    }

    public bool CanReadText => _ocr is not null;

    /// <summary>The accessibility layer, for element targets; null where it is not available.</summary>
    public Access.IAccessibility? Access { get; set; }

    // ------------------------------------------------------------------ templates

    /// <summary>Remember what is in a screen region now, under a name, for image targets.</summary>
    public Template Remember(string name, RectPx region)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new GestureException(ErrorCodes.BadRequest, "give the image a name.");
        if (region.Width is < 8 or > 800 || region.Height is < 8 or > 800)
            throw new GestureException(ErrorCodes.BadRequest, "remember an area 8-800 px wide and high (an icon, a button, a label).");
        var t = new Template(name.Trim(), _screen.Capture(region));
        lock (_gate) _templates[t.Name] = t;
        return t;
    }

    public IReadOnlyList<string> Templates() { lock (_gate) return _templates.Keys.OrderBy(k => k).ToList(); }

    // ------------------------------------------------------------------ finding

    public async Task<IReadOnlyList<TargetHit>> FindAllAsync(Target t, CancellationToken ct)
    {
        if ((t.Text is not null ? 1 : 0) + (t.Image is not null ? 1 : 0) + (t.Element is not null ? 1 : 0) != 1)
            throw new GestureException(ErrorCodes.BadRequest, "a target is text, image or element (one of them).");
        if (t.Element is { } q)
        {
            var access = Access ?? throw new GestureException(ErrorCodes.Failed, "this PC has no accessibility reader, so element targets are not available.");
            var within = t.Region is { Length: 4 } wr ? new RectPx(wr[0], wr[1], wr[2], wr[3]) : (RectPx?)null;
            var found = await access.FindAllAsync(q, within, Math.Max(t.Occurrence, 50), ct).ConfigureAwait(false);
            return found.Where(e => e.Bounds is { Width: > 0, Height: > 0 })
                .Select(e => new TargetHit(e.Bounds!.Value, e.Describe, 1.0)).ToList();
        }
        var region = t.Region is { Length: 4 } r ? new RectPx(r[0], r[1], r[2], r[3]) : _primary();
        if (t.Image is { } name)
        {
            Template? tpl;
            lock (_gate) _templates.TryGetValue(name, out tpl);
            if (tpl is null) throw new GestureException(ErrorCodes.BadRequest, $"no remembered image '{name}'; remember it first.");
            var shot = await Task.Run(() => _screen.Capture(region), ct).ConfigureAwait(false);
            return TemplateMatcher.Find(tpl, shot);
        }
        if (_ocr is null) throw new GestureException(ErrorCodes.Failed, "this PC cannot read text on screen (no OCR engine).");
        var lines = await ReadAsync(region, ct).ConfigureAwait(false);
        return Match(lines, t.Text!);
    }

    public async Task<TargetHit> FindAsync(Target t, CancellationToken ct)
    {
        var all = await FindAllAsync(t, ct).ConfigureAwait(false);
        if (all.Count < t.Occurrence)
            throw new GestureException(ErrorCodes.Failed, all.Count == 0
                ? $"{t.Describe} is not on screen; nothing was done."
                : $"only {all.Count} of {t.Describe} on screen; nothing was done.");
        var hit = all[t.Occurrence - 1];
        return hit with { Bounds = hit.Bounds with { X = hit.Bounds.X + t.OffsetX, Y = hit.Bounds.Y + t.OffsetY } };
    }

    /// <summary>All text in a region, from the cache unless the eyes saw it change since it was read.</summary>
    public async Task<IReadOnlyList<TextHit>> ReadAsync(RectPx region, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_textCache.TryGetValue(region, out var cached) && _eyes is not null && _eyes.Changes.LastChangeIn(region) < cached.ReadAt)
                return cached.Hits;
        }
        var readAt = DateTime.UtcNow;
        var shot = await Task.Run(() => _screen.Capture(region), ct).ConfigureAwait(false);
        var hits = await _ocr!.ReadAsync(shot, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _textCache[region] = (readAt, hits);
            if (_textCache.Count > 64) _textCache.Remove(_textCache.OrderBy(kv => kv.Value.ReadAt).First().Key);
        }
        return hits;
    }

    /// <summary>Lines containing the text; the box is narrowed to the matching words when the reader gave words.</summary>
    internal static IReadOnlyList<TargetHit> Match(IReadOnlyList<TextHit> lines, string text)
    {
        var want = Normalise(text);
        return lines.Where(l => Normalise(l.Text).Contains(want, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.Bounds.Y / 8).ThenBy(l => l.Bounds.X)
            .Select(l => new TargetHit(Narrow(l, want), $"text '{l.Text}'", 1.0))
            .ToList();
    }

    private static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Estimate where in the line the wanted words sit, by character position.</summary>
    private static RectPx Narrow(TextHit line, string want)
    {
        var norm = Normalise(line.Text);
        var at = norm.IndexOf(want, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || norm.Length == 0) return line.Bounds;
        var per = (double)line.Bounds.Width / norm.Length;
        var x = line.Bounds.X + (int)Math.Round(at * per);
        var w = Math.Max(4, (int)Math.Round(want.Length * per));
        return new RectPx(x, line.Bounds.Y, w, line.Bounds.Height);
    }
}
