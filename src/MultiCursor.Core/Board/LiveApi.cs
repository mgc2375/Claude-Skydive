using System.Text.Json;
using System.Text.Json.Nodes;
using MultiCursor.Perception;

namespace MultiCursor.Board;

/// <summary>A rendered look: the clip image.</summary>
public sealed record ClipImage(byte[] Data, string MimeType);

/// <summary>The live pipeline as the server sees it. Null pieces are features that are not running.</summary>
public sealed class LiveServices
{
    public required PerceptionHub Eyes { get; init; }
    public required BoardScheduler Board { get; init; }
    public LiveFolder? Folder { get; init; }
    /// <summary>Renders a clip plan from the screen (Windows: GDI capture).</summary>
    public required Func<ClipPlan, string, int, ClipImage> Render { get; init; }
    public required Func<List<RectPx>> Monitors { get; init; }
    /// <summary>Local sight (text reading, remembered images), when available.</summary>
    public Sight.Finder? Finder { get; init; }
    /// <summary>The apps' accessibility layer (control names, roles, values), when available.</summary>
    public Access.IAccessibility? Access { get; init; }
}

public static class LiveMethods
{
    public const string Look = "look";
    public const string Post = "jobs.post";
    public const string List = "jobs.list";
    public const string Cancel = "jobs.cancel";
    public const string Remember = "sight.remember";
    public const string Read = "sight.read";
    public const string Routines = "routines.list";
    public const string UiTree = "ui.tree";
    public const string UiFind = "ui.find";
    public const string UiAt = "ui.at";
    public static readonly IReadOnlySet<string> All = new HashSet<string> { Look, Post, List, Cancel, Remember, Read, Routines, UiTree, UiFind, UiAt };
}

public sealed class LookParams
{
    public int? Monitor { get; set; }
    /// <summary>Image budget in Claude image tokens (about width * height / 750).</summary>
    public int BudgetTokens { get; set; } = 3000;
    /// <summary>Wait until any of these happens (or timeout_ms) before looking.</summary>
    public List<WatchCondition>? Until { get; set; }
    public int TimeoutMs { get; set; } = 5000;
    public int MaxEvents { get; set; } = 40;
    public string Format { get; set; } = "jpeg";
    public int Quality { get; set; } = 85;
    /// <summary>auto (default): an image only on the first look or when something changed; always; never.</summary>
    public string Image { get; set; } = "auto";
    /// <summary>The brain looking: finished jobs are reported for this brain only.</summary>
    public string? Brain { get; set; }
}

public sealed class LookResult
{
    public string ImageBase64 { get; set; } = "";
    public string MimeType { get; set; } = "";
    public string? ClipPath { get; set; }
    /// <summary>The coordinate space for actions: the base view at the top of the image.</summary>
    public ScreenMapping Mapping { get; set; } = null!;
    public List<ClipCrop> Crops { get; set; } = new();
    public object? Waited { get; set; }
    public List<PerceptionEvent> Events { get; set; } = new();
    public int EventsDropped { get; set; }
    public List<JobStatus> Finished { get; set; } = new();
    /// <summary>Jobs other brains finished since this brain's last look.</summary>
    public int OthersFinished { get; set; }
    /// <summary>Why there is no image (nothing changed), when there is none.</summary>
    public string? NoImage { get; set; }
    /// <summary>The brain these results were filtered for.</summary>
    public string? Brain { get; set; }
    public List<JobStatus> Open { get; set; } = new();
    public List<CursorInfo> Cursors { get; set; } = new();
    public IReadOnlyList<int> Hands { get; set; } = Array.Empty<int>();
    public string Decider { get; set; } = "";
    public string? Paused { get; set; }
    /// <summary>The control with keyboard focus, as the app describes it.</summary>
    public Access.UiElement? Focus { get; set; }
    public long LookMs { get; set; }
}

public sealed class PostParams
{
    public List<JobSpec> Jobs { get; set; } = new();
    public string? Brain { get; set; }
}

public sealed class CancelParams
{
    public List<string> Ids { get; set; } = new();
}

public sealed class RememberParams
{
    public string Name { get; set; } = "";
    /// <summary>[x, y, width, height] in screen pixels.</summary>
    public int[] Region { get; set; } = Array.Empty<int>();
}

public sealed class ReadParams
{
    /// <summary>[x, y, width, height] in screen pixels; omitted = the primary monitor.</summary>
    public int[]? Region { get; set; }
}

public sealed class UiTreeParams
{
    /// <summary>Whose tree: omitted = the foreground window.</summary>
    public Access.UiQuery? Root { get; set; }
    public int[]? Region { get; set; }
    public int Depth { get; set; } = 6;
    public int Max { get; set; } = 200;
}

public sealed class UiFindParams
{
    public Access.UiQuery Element { get; set; } = new();
    public int[]? Region { get; set; }
    public int Max { get; set; } = 20;
}

public sealed class UiAtParams
{
    public int X { get; set; }
    public int Y { get; set; }
}

/// <summary>What one connection has already been shown, so each look reports only what is new.</summary>
public sealed class LookState
{
    public DateTime LastLook { get; set; } = DateTime.MinValue;
    public long LastEvent { get; set; } = -1;
    public long LastResult { get; set; }
}

public static class LiveApi
{
    public static async Task<object> Handle(LiveServices live, Arbiter arbiter, string method, JsonObject? p, LookState look, CancellationToken ct)
    {
        T Read<T>() where T : new() => p is null ? new T() : p.Deserialize<T>(Json.Options) ?? new T();
        switch (method)
        {
            case LiveMethods.Post:
            {
                var post = Read<PostParams>();
                foreach (var j in post.Jobs) j.Brain ??= post.Brain;
                return new { ids = live.Board.Post(post.Jobs) };
            }
            case LiveMethods.List:
                return new { jobs = live.Board.List(), hands = live.Board.Hands, decider = live.Board.DeciderName };
            case LiveMethods.Cancel:
                return new { cancelled = live.Board.Cancel(Read<CancelParams>().Ids) };
            case LiveMethods.Remember:
            {
                var finder = live.Finder ?? throw new GestureException(ErrorCodes.Failed, "local sight is not running.");
                var rp = Read<RememberParams>();
                if (rp.Region is not { Length: 4 } r) throw new GestureException(ErrorCodes.BadRequest, "region is [x, y, width, height].");
                var t = finder.Remember(rp.Name, new RectPx(r[0], r[1], r[2], r[3]));
                return new { remembered = t.Name, width = t.Width, height = t.Height, images = finder.Templates() };
            }
            case LiveMethods.Read:
            {
                var finder = live.Finder ?? throw new GestureException(ErrorCodes.Failed, "local sight is not running.");
                if (!finder.CanReadText) throw new GestureException(ErrorCodes.Failed, "this PC cannot read text on screen (no OCR language installed).");
                var rp = Read<ReadParams>();
                var region = rp.Region is { Length: 4 } r ? new RectPx(r[0], r[1], r[2], r[3]) : live.Monitors()[0];
                var lines = await finder.ReadAsync(region, ct).ConfigureAwait(false);
                return new { lines };
            }
            case LiveMethods.UiTree or LiveMethods.UiFind or LiveMethods.UiAt:
                return await HandleUi(live.Access, method, p, ct).ConfigureAwait(false);
            case LiveMethods.Routines:
                return new { routines = live.Board.Routines?.List() ?? (IReadOnlyList<Routine>)Array.Empty<Routine>() };
            case LiveMethods.Look:
                return await Look(live, arbiter, Read<LookParams>(), look, ct).ConfigureAwait(false);
            default:
                throw new GestureException(ErrorCodes.UnknownMethod, $"Unknown method '{method}'.");
        }
    }

    public static bool IsUi(string method) => method is LiveMethods.UiTree or LiveMethods.UiFind or LiveMethods.UiAt;

    /// <summary>Reading controls: works with or without the live pipeline.</summary>
    public static async Task<object> HandleUi(Access.IAccessibility? reader, string method, JsonObject? p, CancellationToken ct)
    {
        T Read<T>() where T : new() => p is null ? new T() : p.Deserialize<T>(Json.Options) ?? new T();
        switch (method)
        {
            case LiveMethods.UiTree:
            {
                var access = reader ?? throw new GestureException(ErrorCodes.Failed, "the accessibility layer is not running.");
                var tp = Read<UiTreeParams>();
                var tree = await access.TreeAsync(tp.Root, Region(tp.Region), Math.Clamp(tp.Depth, 1, 30), Math.Clamp(tp.Max, 1, 2000), ct).ConfigureAwait(false);
                return new { nodes = tree.Nodes, truncated = tree.Truncated };
            }
            case LiveMethods.UiFind:
            {
                var access = reader ?? throw new GestureException(ErrorCodes.Failed, "the accessibility layer is not running.");
                var fp = Read<UiFindParams>();
                if (fp.Element.IsEmpty) throw new GestureException(ErrorCodes.BadRequest, "say what to find: name, role, automation_id or id.");
                var found = await access.FindAllAsync(fp.Element, Region(fp.Region), Math.Clamp(fp.Max, 1, 500), ct).ConfigureAwait(false);
                return new { controls = found };
            }
            case LiveMethods.UiAt:
            {
                var access = reader ?? throw new GestureException(ErrorCodes.Failed, "the accessibility layer is not running.");
                var ap = Read<UiAtParams>();
                return new { control = await access.ElementAtAsync(new PointPx(ap.X, ap.Y), null, ct).ConfigureAwait(false) };
            }
            default:
                throw new GestureException(ErrorCodes.UnknownMethod, $"Unknown method '{method}'.");
        }
    }

    private static RectPx? Region(int[]? r) => r switch
    {
        null => null,
        { Length: 4 } => new RectPx(r[0], r[1], r[2], r[3]),
        _ => throw new GestureException(ErrorCodes.BadRequest, "region is [x, y, width, height]."),
    };

    private static async Task<LookResult> Look(LiveServices live, Arbiter arbiter, LookParams p, LookState look, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var monitors = live.Monitors();
        var index = p.Monitor ?? 0;
        if (index < 0 || index >= monitors.Count)
            throw new GestureException(ErrorCodes.BadRequest, $"monitor {index} does not exist; there are {monitors.Count}.");
        var monitor = monitors[index];

        object? waited = null;
        if (p.Until is { Count: > 0 } until)
        {
            var r = await live.Eyes.WaitAsync(until, TimeSpan.FromMilliseconds(Math.Clamp(p.TimeoutMs, 0, 120_000)), ct).ConfigureAwait(false);
            waited = new { met = r.Met, condition = r.Description, ms = r.ElapsedMs };
        }

        var first = look.LastLook == DateTime.MinValue;
        var since = first ? DateTime.UtcNow : look.LastLook;
        var all = live.Eyes.EventsAfter(look.LastEvent, PerceptionHub.MaxEvents);
        var events = all.TakeLast(Math.Clamp(p.MaxEvents, 0, 500)).ToList();
        var changed = first ? Array.Empty<RectPx>() : live.Eyes.Changes.ChangedSince(since, monitor);
        var priority = all.Where(e => e.Ui?.Bounds is not null && e.Kind is UiKinds.WindowOpened or UiKinds.MenuOpened or UiKinds.Focus)
            .Select(e => e.Ui!.Bounds!.Value).ToList();
        var plan = ClipPlanner.Plan(monitor, changed, priority, p.BudgetTokens);
        var format = p.Format?.ToLowerInvariant() == "png" ? "png" : "jpeg";
        // A still screen needs no new picture: the brain's last one is still true. Skipping it saves the
        // capture, the encode and, above all, the brain's image tokens and reading time.
        var screenChanged = changed.Count > 0 || events.Any(e => e.Kind != PerceptionEvent.Note);
        var wantImage = p.Image?.ToLowerInvariant() switch
        {
            "always" => true,
            "never" => false,
            _ => first || screenChanged,
        };
        var image = wantImage
            ? await Task.Run(() => live.Render(plan, format, Math.Clamp(p.Quality, 50, 100)), ct).ConfigureAwait(false)
            : null;

        var allFinished = live.Board.FinishedAfter(look.LastResult).ToList();
        var finished = p.Brain is null ? allFinished : allFinished.Where(j => j.Brain == p.Brain || j.Brain is null).ToList();
        var result = new LookResult
        {
            ImageBase64 = image is null ? "" : Convert.ToBase64String(image.Data),
            MimeType = image?.MimeType ?? "",
            NoImage = image is null ? (p.Image == "never" ? "not asked for" : "nothing on screen changed since your last look; your last image is still current") : null,
            OthersFinished = allFinished.Count - finished.Count,
            Brain = p.Brain,
            Mapping = plan.Base,
            Crops = plan.Crops.ToList(),
            Waited = waited,
            Events = events,
            EventsDropped = all.Count - events.Count,
            Finished = finished,
            Open = live.Board.List(includeFinished: false).ToList(),
            Cursors = arbiter.List().ToList(),
            Hands = live.Board.Hands,
            Decider = live.Board.DeciderName,
            Paused = arbiter.PauseReason,
        };
        if (live.Folder is { } folder && image is not null)
        {
            try
            {
                result.ClipPath = folder.WriteClip(image.Data, format == "png" ? ".png" : ".jpg",
                    new { mapping = plan.Base, crops = plan.Crops, events = events.Count });
            }
            catch { /* the folder is a convenience; the look still succeeds */ }
        }

        look.LastLook = DateTime.UtcNow;
        look.LastEvent = all.Count > 0 ? all[^1].Seq : Math.Max(look.LastEvent, live.Eyes.LatestSeq);
        look.LastResult = Math.Max(look.LastResult, allFinished.Select(f => f.ResultSeq).DefaultIfEmpty(0).Max());
        if (live.Access is { } acc)
        {
            try
            {
                using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quick.CancelAfter(300);
                result.Focus = await acc.FocusedAsync(quick.Token).ConfigureAwait(false);
            }
            catch { /* focus is a nicety; never slow a look down for it */ }
        }
        result.LookMs = sw.ElapsedMilliseconds;
        return result;
    }
}
