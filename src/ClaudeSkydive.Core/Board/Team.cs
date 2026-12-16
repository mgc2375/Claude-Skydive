using System.Text;
using ClaudeSkydive.Access;

namespace ClaudeSkydive.Board;

public enum AreaState { Open, Claimed, Done, Blocked }

/// <summary>
/// A piece of the work one brain takes on: a part of the screen, a window, a lane, and/or a list of
/// items (levels, rooms, sheets...). While a brain has it, no other brain's job may touch it.
/// </summary>
public sealed class Area
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>What to do in it, from the lead.</summary>
    public string? Description { get; set; }
    /// <summary>[x, y, width, height] in screen pixels: its part of the screen. Its looks show only this.</summary>
    public int[]? Region { get; set; }
    /// <summary>A window title (contains): controls in that window belong to it.</summary>
    public string? Window { get; set; }
    /// <summary>Jobs in this area run one at a time in this lane (set for you when you post into your area).</summary>
    public string? Lane { get; set; }
    /// <summary>The items it covers, for areas that are lists rather than places.</summary>
    public List<string>? Items { get; set; }
    public AreaState State { get; set; } = AreaState.Open;
    public string? Owner { get; set; }
    /// <summary>Who planned it.</summary>
    public string? Lead { get; set; }
    /// <summary>The owner's last word on it (what was done, why it is blocked).</summary>
    public string? Outcome { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? EndedAt { get; set; }

    public RectPx? Rect => Region is { Length: 4 } r ? new RectPx(r[0], r[1], r[2], r[3]) : null;

    public string Line() =>
        $"[{Id}] {Name} - {State.ToString().ToLowerInvariant()}" + (Owner is null ? "" : $" by {Owner}") +
        (Description is null ? "" : $": {Description}") +
        (Items is { Count: > 0 } it ? $" (items: {string.Join(", ", it.Take(12))}{(it.Count > 12 ? $" +{it.Count - 12}" : "")})" : "") +
        (Region is { Length: 4 } r ? $" [screen {r[0]},{r[1]} {r[2]}x{r[3]}]" : "") +
        (Window is null ? "" : $" [window ~'{Window}']") +
        (Outcome is null ? "" : $" -> {Outcome}");
}

/// <summary>A note one brain leaves for another (or for everyone).</summary>
public sealed record TeamNote(long Seq, string From, string? To, string? Area, string Text, DateTime At)
{
    public string Line() => $"{From}{(To is null ? "" : $" -> {To}")}{(Area is null ? "" : $" [{Area}]")}: {Text}";
}

/// <summary>
/// Brains working as a team: a lead splits the work into areas, workers claim them, nobody touches
/// an area someone else has, and everyone leaves notes. The hands stay shared; the board shares
/// them fairly between brains.
/// </summary>
public sealed class TeamBoard
{
    private readonly object _gate = new();
    private readonly List<Area> _areas = new();
    private readonly List<TeamNote> _notes = new();
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.OrdinalIgnoreCase);
    private long _noteSeq;
    private int _nextArea;

    /// <summary>A brain silent this long loses its claims (the area opens again for others).</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(3);
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    public event Action<string>? Said;

    // ------------------------------------------------------------------ the plan

    public IReadOnlyList<Area> Plan(string lead, IEnumerable<Area> areas)
    {
        var added = new List<Area>();
        lock (_gate)
        {
            Touch(lead);
            foreach (var a in areas)
            {
                if (string.IsNullOrWhiteSpace(a.Name)) throw new GestureException(ErrorCodes.BadRequest, "every area needs a name.");
                if (a.Region is not null && a.Region.Length != 4) throw new GestureException(ErrorCodes.BadRequest, $"area '{a.Name}': region is [x, y, width, height].");
                a.Id = string.IsNullOrWhiteSpace(a.Id) ? $"a{++_nextArea}" : a.Id.Trim();
                if (_areas.Any(x => x.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase)) || added.Any(x => x.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase)))
                    throw new GestureException(ErrorCodes.BadRequest, $"area id '{a.Id}' is already used.");
                a.Lane ??= $"area:{a.Id}";
                a.Lead = lead;
                a.State = AreaState.Open;
                a.Owner = null;
                added.Add(a);
            }
            _areas.AddRange(added);
        }
        Said?.Invoke($"{lead} planned {added.Count} area(s): {string.Join(", ", added.Select(a => a.Name))}");
        return added;
    }

    /// <summary>Take an area: the one named, or the first open one. Null when none is open.</summary>
    public Area? Claim(string brain, string? id)
    {
        Area? a;
        lock (_gate)
        {
            Touch(brain);
            Expire();
            if (id is not null)
            {
                a = Find(id) ?? throw new GestureException(ErrorCodes.BadRequest, $"no area '{id}'.");
                if (a.State == AreaState.Claimed && !Is(a.Owner, brain))
                    throw new GestureException(ErrorCodes.Busy, $"area '{a.Name}' is {a.Owner}'s. Take another, or leave them a note.");
                if (a.State == AreaState.Done) throw new GestureException(ErrorCodes.BadRequest, $"area '{a.Name}' is done already.");
            }
            else
            {
                a = _areas.FirstOrDefault(x => x.State == AreaState.Claimed && Is(x.Owner, brain))
                    ?? _areas.FirstOrDefault(x => x.State == AreaState.Open);
                if (a is null) return null;
            }
            if (!(a.State == AreaState.Claimed && Is(a.Owner, brain)))
            {
                a.State = AreaState.Claimed;
                a.Owner = brain;
                a.ClaimedAt = Clock();
                a.Outcome = null;
            }
            a = Copy(a);
        }
        Said?.Invoke($"{brain} took area {a.Name}");
        return a;
    }

    /// <summary>The owner ends its work on an area: done, blocked (with why), or open (give it back).</summary>
    public Area Release(string brain, string id, AreaState state, string? outcome)
    {
        Area copy;
        lock (_gate)
        {
            Touch(brain);
            var a = Find(id) ?? throw new GestureException(ErrorCodes.BadRequest, $"no area '{id}'.");
            if (!Is(a.Owner, brain) && !Is(a.Lead, brain))
                throw new GestureException(ErrorCodes.BadRequest, $"area '{a.Name}' is {(a.Owner is null ? "nobody's" : a.Owner + "'s")}; only its owner or the lead can end it.");
            if (state == AreaState.Claimed) throw new GestureException(ErrorCodes.BadRequest, "use claim to take an area.");
            a.State = state;
            a.Outcome = string.IsNullOrWhiteSpace(outcome) ? null : outcome.Trim();
            a.EndedAt = state == AreaState.Open ? null : Clock();
            if (state == AreaState.Open) a.Owner = null;
            copy = Copy(a);
        }
        Note(brain, null, copy.Id, $"area {copy.Name} {state.ToString().ToLowerInvariant()}" + (copy.Outcome is null ? "" : $": {copy.Outcome}"));
        return copy;
    }

    public IReadOnlyList<Area> Areas()
    {
        lock (_gate) { Expire(); return _areas.Select(Copy).ToList(); }
    }

    public Area? AreaById(string id)
    {
        lock (_gate) return Find(id) is { } a ? Copy(a) : null;
    }

    // ------------------------------------------------------------------ notes

    public TeamNote Note(string from, string? to, string? area, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new GestureException(ErrorCodes.BadRequest, "a note needs text.");
        TeamNote n;
        lock (_gate)
        {
            Touch(from);
            if (area is not null && Find(area) is null) throw new GestureException(ErrorCodes.BadRequest, $"no area '{area}'.");
            n = new TeamNote(++_noteSeq, from, string.IsNullOrWhiteSpace(to) ? null : to.Trim(), area, text.Trim(), Clock());
            _notes.Add(n);
            if (_notes.Count > 2000) _notes.RemoveRange(0, _notes.Count - 2000);
        }
        Said?.Invoke($"note {n.Line()}");
        return n;
    }

    /// <summary>Notes for this brain after a point: to everyone, to it, or to an area it owns. Not its own.</summary>
    public IReadOnlyList<TeamNote> NotesFor(string brain, long after)
    {
        lock (_gate)
        {
            // To nobody in particular = to everyone; to a brain = to that brain only, or to the owner of an area named as "to".
            var owned = _areas.Where(a => Is(a.Owner, brain)).SelectMany(a => new[] { a.Id, a.Name }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _notes.Where(n => n.Seq > after && !Is(n.From, brain) && (n.To is null || Is(n.To, brain) || owned.Contains(n.To))).ToList();
        }
    }

    public long LatestNote { get { lock (_gate) return _noteSeq; } }

    // ------------------------------------------------------------------ brains

    /// <summary>A brain is alive (any call it makes).</summary>
    public void Touch(string brain)
    {
        lock (_gate) _seen[brain] = Clock();
    }

    public IReadOnlyDictionary<string, DateTime> Brains() { lock (_gate) return new Dictionary<string, DateTime>(_seen); }

    /// <summary>Claims of brains that went quiet go back to open, with a note saying so.</summary>
    private void Expire()
    {
        var now = Clock();
        foreach (var a in _areas.Where(a => a.State == AreaState.Claimed && a.Owner is not null))
        {
            if (_seen.TryGetValue(a.Owner!, out var last) && now - last < StaleAfter) continue;
            var who = a.Owner!;
            a.State = AreaState.Open;
            a.Owner = null;
            a.Outcome = $"{who} went quiet; open again";
            _notes.Add(new TeamNote(++_noteSeq, "team", null, a.Id, $"{who} went quiet for {StaleAfter.TotalMinutes:0} min; area {a.Name} is open again.", now));
        }
    }

    // ------------------------------------------------------------------ keeping out of each other's way

    /// <summary>
    /// Check a job against the areas: an error when it touches an area another brain has; when it is in
    /// the poster's own area and has no lane, it takes the area's lane. Jobs that touch no area pass.
    /// </summary>
    public string? Admit(JobSpec job, string brain)
    {
        var print = Footprint.Of(job);
        lock (_gate)
        {
            Expire();
            foreach (var a in _areas.Where(a => a.State == AreaState.Claimed))
            {
                if (!Touches(a, print, job.Lane)) continue;
                if (!Is(a.Owner, brain))
                    return $"it touches area '{a.Name}', which {a.Owner} is working on. Leave {a.Owner} a note (team_note) instead.";
                job.Lane ??= a.Lane;
            }
        }
        return null;
    }

    private static bool Touches(Area a, Footprint f, string? lane)
    {
        if (lane is not null && string.Equals(lane, a.Lane, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Rect is { } r && f.Points.Any(r.Contains)) return true;
        if (a.Window is { } w && f.Windows.Any(x => x.Contains(w, StringComparison.OrdinalIgnoreCase) || w.Contains(x, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    // ------------------------------------------------------------------ reports

    public string Status(string? brain)
    {
        var areas = Areas();
        if (areas.Count == 0) return "No team plan yet.";
        var sb = new StringBuilder();
        sb.AppendLine($"{areas.Count(a => a.State == AreaState.Done)} done, {areas.Count(a => a.State == AreaState.Claimed)} in progress, " +
                      $"{areas.Count(a => a.State == AreaState.Open)} open, {areas.Count(a => a.State == AreaState.Blocked)} blocked.");
        foreach (var a in areas) sb.AppendLine((brain is not null && Is(a.Owner, brain) ? "* " : "  ") + a.Line());
        var brains = Brains();
        if (brains.Count > 0)
            sb.AppendLine("Brains: " + string.Join(", ", brains.OrderBy(b => b.Key).Select(b => $"{b.Key} ({(int)(Clock() - b.Value).TotalSeconds} s ago)")));
        return sb.ToString();
    }

    private Area? Find(string id) => _areas.FirstOrDefault(a => a.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase) || a.Name.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool Is(string? a, string? b) => a is not null && b is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static Area Copy(Area a) => new()
    {
        Id = a.Id, Name = a.Name, Description = a.Description, Region = a.Region?.ToArray(), Window = a.Window, Lane = a.Lane,
        Items = a.Items?.ToList(), State = a.State, Owner = a.Owner, Lead = a.Lead, Outcome = a.Outcome, ClaimedAt = a.ClaimedAt, EndedAt = a.EndedAt,
    };
}

/// <summary>Where a job acts: the screen points its steps aim at and the windows its controls are in.</summary>
public sealed class Footprint
{
    public List<PointPx> Points { get; } = new();
    public List<string> Windows { get; } = new();

    public static Footprint Of(JobSpec job)
    {
        var f = new Footprint();
        foreach (var o in job.Options)
        {
            if (o.Do is { } g) f.Add(g);
            foreach (var st in o.Run?.Steps ?? new()) if (st.Do is { } d) f.Add(d);
        }
        if (job.When is not null) f.Add(job.When);
        if (job.Expect is not null) f.Add(job.Expect);
        return f;
    }

    private void Add(Perception.WatchCondition c)
    {
        switch (c)
        {
            case Perception.ControlCondition cc: Add(cc.Element); break;
            case Perception.SeenCondition { Target: { } t }: Add(t); break;
        }
    }

    private void Add(Sight.Target t)
    {
        if (t.Element is { } q) Add(q);
        if (t.Region is { Length: 4 } r) Points.Add(new PointPx(r[0] + r[2] / 2, r[1] + r[3] / 2));
    }

    private void Add(UiQuery q)
    {
        if (q.Window is { Length: > 0 } w) Windows.Add(w);
    }

    private void Add(Gesture g)
    {
        void P(int x, int y) => Points.Add(new PointPx(x, y));
        switch (g)
        {
            case ClickGesture c: if (c.Target is { } t) Add(t); else P(c.X, c.Y); break;
            case PressGesture p: P(p.X, p.Y); break;
            case ReleaseGesture { X: { } rx, Y: { } ry }: P(rx, ry); break;
            case DragGesture d:
                foreach (var pt in d.Path) if (pt is { Length: 2 }) P(pt[0], pt[1]);
                if (d.From is { } from) Add(from);
                if (d.To is { } to) Add(to);
                break;
            case ScrollGesture s: if (s.Target is { } st) Add(st); else P(s.X, s.Y); break;
            case HoverGesture h: if (h.Target is { } ht) Add(ht); else P(h.X, h.Y); break;
            case TypeGesture ty:
                if (ty.FocusTarget is { } ft) Add(ft); else if (ty.FocusX is { } fx && ty.FocusY is { } fy) P(fx, fy);
                break;
            case KeysGesture k:
                if (k.FocusTarget is { } kt) Add(kt); else if (k.FocusX is { } kx && k.FocusY is { } ky) P(kx, ky);
                break;
            case UiGesture u:
                if (u.Element is { } q) Add(q);
                if (u.X is { } ux && u.Y is { } uy) P(ux, uy);
                break;
            case SequenceGesture q2: foreach (var st2 in q2.Steps) Add(st2); break;
        }
    }
}
