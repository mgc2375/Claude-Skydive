using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeSkydive.Board;

/// <summary>
/// A playbook that worked, kept under a name so a brain can do the same thing again in one line with
/// different values. Placeholders like {{width}} in any text of the playbook (typed text, key
/// combos, names in conditions, text targets) are filled from the arguments each time.
/// </summary>
public sealed class Routine
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<string> Params { get; set; } = new();
    public Playbook Playbook { get; set; } = null!;
    public DateTime SavedAt { get; set; }
    public int Uses { get; set; }
    public int Successes { get; set; }
}

/// <summary>Where a successful playbook is saved: name and description; parameters are the {{...}} it uses.</summary>
public sealed class SaveAs
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}

/// <summary>Routines on disk (live folder / routines / name.json), loaded at start, saved on change.</summary>
public sealed class RoutineStore
{
    private static readonly Regex Placeholder = new(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}", RegexOptions.Compiled);
    private readonly string? _dir;
    private readonly Dictionary<string, Routine> _routines = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public RoutineStore(string? directory)
    {
        _dir = directory;
        if (_dir is null) return;
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir, "*.json"))
        {
            try { var r = Json.Deserialize<Routine>(File.ReadAllText(f)); _routines[r.Name] = r; }
            catch { /* a broken file is skipped, not fatal */ }
        }
    }

    public IReadOnlyList<Routine> List() { lock (_gate) return _routines.Values.OrderBy(r => r.Name).ToList(); }

    public Routine? Get(string name) { lock (_gate) return _routines.TryGetValue(name, out var r) ? r : null; }

    public static IReadOnlyList<string> ParamsOf(Playbook p) =>
        Placeholder.Matches(Json.Serialize(p)).Select(m => m.Groups[1].Value).Distinct().ToList();

    public Routine Save(SaveAs spec, Playbook template)
    {
        if (string.IsNullOrWhiteSpace(spec.Name)) throw new GestureException(ErrorCodes.BadRequest, "save_as needs a name.");
        Routine r;
        lock (_gate)
        {
            var name = spec.Name.Trim();
            var old = _routines.GetValueOrDefault(name);
            r = new Routine
            {
                Name = name, Description = spec.Description ?? old?.Description, Params = ParamsOf(template).ToList(),
                Playbook = template, SavedAt = DateTime.UtcNow, Uses = old?.Uses ?? 0, Successes = old?.Successes ?? 0,
            };
            _routines[name] = r;
        }
        Persist(r);
        return r;
    }

    public void Record(string name, bool success)
    {
        Routine? r;
        lock (_gate)
        {
            if (!_routines.TryGetValue(name, out r)) return;
            r.Uses++;
            if (success) r.Successes++;
        }
        Persist(r);
    }

    /// <summary>The routine's playbook with every placeholder filled in.</summary>
    public Playbook Expand(string name, IReadOnlyDictionary<string, string>? args)
    {
        var r = Get(name) ?? throw new GestureException(ErrorCodes.BadRequest, $"there is no routine '{name}'.");
        return Fill(r.Playbook, args, $"routine '{r.Name}'");
    }

    /// <summary>Fill placeholders in any playbook (a fresh one with args, before it is saved as a routine).</summary>
    public static Playbook Fill(Playbook template, IReadOnlyDictionary<string, string>? args, string what = "the playbook")
    {
        var json = Json.Serialize(template);
        var needed = Placeholder.Matches(json).Select(m => m.Groups[1].Value).Distinct().ToList();
        if (needed.Count == 0 && (args is null || args.Count == 0)) return template;
        var given = args ?? new Dictionary<string, string>();
        var missing = needed.Where(n => !given.ContainsKey(n)).ToList();
        if (missing.Count > 0) throw new GestureException(ErrorCodes.BadRequest, $"{what} needs {string.Join(", ", missing)}.");
        var extra = given.Keys.Where(k => !needed.Contains(k)).ToList();
        if (extra.Count > 0) throw new GestureException(ErrorCodes.BadRequest, $"{what} has no {string.Join(", ", extra)} (it takes {string.Join(", ", needed)}).");
        // Values are JSON-escaped, so a quote or backslash in an argument cannot change the playbook's shape.
        var filled = Placeholder.Replace(json, m => JsonSerializer.Serialize(given[m.Groups[1].Value], Json.Options)[1..^1]);
        return Json.Deserialize<Playbook>(filled);
    }

    private void Persist(Routine r)
    {
        if (_dir is null) return;
        try
        {
            var safe = string.Concat(r.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var path = Path.Combine(_dir, safe + ".json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(r, Json.Options));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch { /* the store in memory is still right */ }
    }
}
