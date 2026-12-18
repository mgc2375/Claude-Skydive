using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Board;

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
    /// <summary>NVIDIA's hosted vision (describe, locate, check, read), when it has a key and may see the screen.</summary>
    public Remote.RemoteVision? Remote { get; init; }
    /// <summary>Screen changes described in words as they happen.</summary>
    public Remote.Digester? Digester { get; init; }
    /// <summary>Brains working as a team (areas, claims, notes).</summary>
    public TeamBoard Team { get; init; } = new();
    /// <summary>What each brain has been shown, so brains sharing one connection (helper agents) each see their own news.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, LookState> Looks { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Show the person a short message from Claude (text, seconds) in the caption; null where there is no caption.</summary>
    public Action<string, int>? Tell { get; set; }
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
    public const string TeamPlan = "team.plan";
    public const string TeamClaim = "team.claim";
    public const string TeamRelease = "team.release";
    public const string TeamNote = "team.note";
    public const string TeamStatus = "team.status";
    public const string Tell = "user.tell";
    public static readonly IReadOnlySet<string> All = new HashSet<string>
    {
        Look, Post, List, Cancel, Remember, Read, Routines, UiTree, UiFind, UiAt, TeamPlan, TeamClaim, TeamRelease, TeamNote, TeamStatus, Tell,
    };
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
    /// <summary>
    /// auto (default): an image only on the first look or when something changed - and, with the NVIDIA layer's
    /// digests on, not even then when the change is already described in words; digest: the same, always preferring words;
    /// always; never.
    /// </summary>
    public string Image { get; set; } = "auto";
    /// <summary>How long a look may wait for the description of the latest change to arrive.</summary>
    public int DigestWaitMs { get; set; } = 3000;
    /// <summary>The brain looking: finished jobs are reported for this brain only.</summary>
    public string? Brain { get; set; }
    /// <summary>Look at this team area only (its part of the screen, its events): fewer tokens, sharper detail.</summary>
    public string? Area { get; set; }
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
    /// <summary>Notes from other brains since this brain's last look.</summary>
    public List<TeamNote> Notes { get; set; } = new();
    /// <summary>The area this look is of, when one was asked for.</summary>
    public Area? Area { get; set; }
    /// <summary>The NVIDIA layer, when it is set up.</summary>
    public string? Remote { get; set; }
    /// <summary>One line on the team's progress, when there is a plan.</summary>
    public string? Team { get; set; }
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
    public long LastNote { get; set; }
}

public sealed class TeamPlanParams
{
    public string? Brain { get; set; }
    public List<Area> Areas { get; set; } = new();
}

public sealed class TeamClaimParams
{
    public string? Brain { get; set; }
    /// <summary>The area to take (id or name); omitted = the first open one.</summary>
    public string? Area { get; set; }
}

public sealed class TeamReleaseParams
{
    public string? Brain { get; set; }
    public string Area { get; set; } = "";
    public AreaState State { get; set; } = AreaState.Done;
    public string? Outcome { get; set; }
}

public sealed class TellParams
{
    public string Text { get; set; } = "";
    public int Seconds { get; set; } = 6;
    public string? Brain { get; set; }
}

public sealed class TeamNoteParams
{
    public string? Brain { get; set; }
    /// <summary>A brain's name, or an area (its owner gets it); omitted = everyone.</summary>
    public string? To { get; set; }
    public string? Area { get; set; }
    public string Text { get; set; } = "";
}

public sealed class TeamStatusParams
{
    public string? Brain { get; set; }
}

public static class LiveApi
{
    public static async Task<object> Handle(LiveServices live, Arbiter arbiter, string method, JsonObject? p, LookState look, CancellationToken ct)
    {
        T Read<T>() where T : new() => p is null ? new T() : p.Deserialize<T>(Json.Options) ?? new T();
        await live.Eyes.WakeAsync(ct).ConfigureAwait(false);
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
            {
                var lp = Read<LookParams>();
                var state = lp.Brain is null ? look : live.Looks.GetOrAdd(lp.Brain, _ => new LookState());
                return await Look(live, arbiter, lp, state, ct).ConfigureAwait(false);
            }
            case LiveMethods.TeamPlan:
            {
                var tp = Read<TeamPlanParams>();
                var plan = live.Team.Plan(Who(tp.Brain), tp.Areas);
                return new { areas = plan, status = live.Team.Status(tp.Brain) };
            }
            case LiveMethods.TeamClaim:
            {
                var cp = Read<TeamClaimParams>();
                var area = live.Team.Claim(Who(cp.Brain), cp.Area);
                return new { area, status = live.Team.Status(cp.Brain) };
            }
            case LiveMethods.TeamRelease:
            {
                var rp = Read<TeamReleaseParams>();
                return new { area = live.Team.Release(Who(rp.Brain), rp.Area, rp.State, rp.Outcome), status = live.Team.Status(rp.Brain) };
            }
            case LiveMethods.Tell:
            {
                var tp = Read<TellParams>();
                var text = tp.Text.Trim();
                if (text.Length == 0) throw new GestureException(ErrorCodes.BadRequest, "text is the message for the person.");
                if (text.Length > 300) text = text[..297] + "...";
                var tell = live.Tell ?? throw new GestureException(ErrorCodes.Failed, "this machine has no caption to show messages in.");
                tell(text, Math.Clamp(tp.Seconds, 2, 30));
                live.Eyes.Add(PerceptionEvent.Note, $"{tp.Brain ?? "Claude"} told the user: {text}");
                return new { shown = text };
            }
            case LiveMethods.TeamNote:
            {
                var np = Read<TeamNoteParams>();
                return new { note = live.Team.Note(Who(np.Brain), np.To, np.Area, np.Text) };
            }
            case LiveMethods.TeamStatus:
            {
                var sp = Read<TeamStatusParams>();
                if (sp.Brain is not null) live.Team.Touch(sp.Brain);
                return new { status = live.Team.Status(sp.Brain), areas = live.Team.Areas() };
            }
            default:
                throw new GestureException(ErrorCodes.UnknownMethod, $"Unknown method '{method}'.");
        }
    }

    private static string Who(string? brain) =>
        string.IsNullOrWhiteSpace(brain) ? throw new GestureException(ErrorCodes.BadRequest, "say which brain you are (brain).") : brain.Trim();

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
        Area? area = null;
        if (p.Brain is not null) live.Team.Touch(p.Brain);
        if (p.Area is not null)
        {
            area = live.Team.AreaById(p.Area) ?? throw new GestureException(ErrorCodes.BadRequest, $"no team area '{p.Area}'.");
            // An area with a place on screen is looked at alone: its own picture, its own changes and events.
            if (area.Rect is { Width: > 0, Height: > 0 } ar) monitor = ar;
        }

        object? waited = null;
        if (p.Until is { Count: > 0 } until)
        {
            var r = await live.Eyes.WaitAsync(until, TimeSpan.FromMilliseconds(Math.Clamp(p.TimeoutMs, 0, 120_000)), ct).ConfigureAwait(false);
            waited = new { met = r.Met, condition = r.Description, ms = r.ElapsedMs };
        }

        var first = look.LastLook == DateTime.MinValue;
        var since = first ? DateTime.UtcNow : look.LastLook;
        // Words instead of a picture: when the change since the last look is (or soon will be) described,
        // the brain reads the digest events and needs no image tokens or image reading time.
        var digestMode = p.Image?.ToLowerInvariant() switch
        {
            "digest" => true,
            "auto" or null => live.Remote?.Options.DigestInsteadOfImage == true,
            _ => false,
        };
        var described = false;
        if (digestMode && !first && live.Digester is { } dg && live.Remote is { CanSee: true })
        {
            var lastChange = live.Eyes.Changes.LastChangeIn(monitor);
            if (lastChange > since)
            {
                var giveUp = DateTime.UtcNow + TimeSpan.FromMilliseconds(Math.Clamp(p.DigestWaitMs, 0, 10_000));
                while (dg.CoveredUntil < lastChange && DateTime.UtcNow < giveUp)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    lastChange = live.Eyes.Changes.LastChangeIn(monitor);
                }
                described = dg.CoveredUntil >= lastChange;
            }
        }
        var all = live.Eyes.EventsAfter(look.LastEvent, PerceptionHub.MaxEvents);
        var newest = all.Count > 0 ? all[^1].Seq : Math.Max(look.LastEvent, live.Eyes.LatestSeq);
        if (area?.Rect is { } only)
            all = all.Where(e => e.Regions is not { Count: > 0 } rs || rs.Any(r => r.X < only.Right && only.X < r.Right && r.Y < only.Bottom && only.Y < r.Bottom)).ToList();
        var events = all.TakeLast(Math.Clamp(p.MaxEvents, 0, 500)).ToList();
        var changed = first ? Array.Empty<RectPx>() : live.Eyes.Changes.ChangedSince(since, monitor);
        var priority = all.Where(e => e.Ui?.Bounds is not null && e.Kind is UiKinds.WindowOpened or UiKinds.MenuOpened or UiKinds.Focus)
            .Select(e => e.Ui!.Bounds!.Value)
            // Where the person pointed (webcam gestures), or had the mouse when they spoke to Claude, is always shown sharp.
            .Concat(all.Where(e => e.Kind is PerceptionEvent.Pointing or PerceptionEvent.Said && e.Regions is { Count: > 0 }).SelectMany(e => e.Regions!))
            .ToList();
        var plan = ClipPlanner.Plan(monitor, changed, priority, p.BudgetTokens);
        var format = p.Format?.ToLowerInvariant() == "png" ? "png" : "jpeg";
        // A still screen needs no new picture: the brain's last one is still true. Skipping it saves the
        // capture, the encode and, above all, the brain's image tokens and reading time.
        var screenChanged = changed.Count > 0 || events.Any(e => e.Kind != PerceptionEvent.Note);
        var wantImage = p.Image?.ToLowerInvariant() switch
        {
            "always" => true,
            "never" => false,
            _ => first || screenChanged && !described,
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
            NoImage = image is null ? (p.Image == "never" ? "not asked for"
                : described ? "what changed is described in words in the digest events below; look with image always if you need to see it"
                : "nothing on screen changed since your last look; your last image is still current") : null,
            Remote = live.Remote?.Status(),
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
        look.LastEvent = newest;
        look.LastResult = Math.Max(look.LastResult, allFinished.Select(f => f.ResultSeq).DefaultIfEmpty(0).Max());
        if (p.Brain is not null)
        {
            result.Notes = live.Team.NotesFor(p.Brain, look.LastNote).ToList();
            look.LastNote = Math.Max(look.LastNote, live.Team.LatestNote);
        }
        result.Area = area;
        var areas = live.Team.Areas();
        if (areas.Count > 0)
            result.Team = $"team: {areas.Count(a => a.State == AreaState.Done)}/{areas.Count} areas done, " +
                          $"{areas.Count(a => a.State == AreaState.Claimed)} in progress, {areas.Count(a => a.State == AreaState.Open)} open" +
                          (areas.Any(a => a.State == AreaState.Blocked) ? $", {areas.Count(a => a.State == AreaState.Blocked)} blocked" : "");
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
