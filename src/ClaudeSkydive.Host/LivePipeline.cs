using System.Text;
using ClaudeSkydive.Board;
using ClaudeSkydive.Decide;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Host;

public sealed record LiveOptions(int Hands, int Fps, string Folder, string? LayaDirectory, bool UseLaya, InputRoute HandInput = InputRoute.Auto,
    /// <summary>Close the eyes this long after an agent last used them; null = always open.</summary>
    TimeSpan? SleepAfter = null);

/// <summary>Swaps in the decision model once it has loaded, so the daemon starts at once.</summary>
public sealed class SwappableDecider : IDecider
{
    private volatile IDecider _inner = new DirectOnlyDecider();
    public string Name => _inner.Name;
    public void Set(IDecider d) => _inner = d;
    public Task<IReadOnlyList<Decision>> DecideAsync(IReadOnlyList<DecisionRequest> requests, CancellationToken ct) => _inner.DecideAsync(requests, ct);
}

/// <summary>Eyes (frames + UI events), the job board with its hands, the decision model and the live folder.</summary>
public sealed class LivePipeline : IDisposable
{
    private readonly Arbiter _arbiter;
    private readonly FrameGrabber _eyes;
    private readonly IDisposable? _ui;
    private readonly IPlatform _platform;
    private readonly SwappableDecider _decider = new();
    private readonly int _fps;
    private readonly ClaudeSkydive.Direct.IDirectRoute? _direct;
    private LayaDecider? _laya;
    private readonly ClaudeSkydive.Remote.NvidiaClient? _nvidia;
    private readonly ClaudeSkydive.Remote.Digester? _digester;
    public ClaudeSkydive.Remote.RemoteVision? Remote { get; }

    public PerceptionHub Hub { get; } = new(new ChangeTracker(cell: 8));
    public ClaudeSkydive.Sight.Finder Finder { get; }
    private readonly string _sight = "";
    public BoardScheduler Board { get; }
    public LiveFolder Folder { get; }
    public LiveServices Services { get; }
    /// <summary>The eyes' last frame time, for self tests and the state file.</summary>
    public double LastGrabMs => _eyes.LastGrabMs;

    public LivePipeline(Arbiter arbiter, LiveOptions o, IPlatform platform)
    {
        _arbiter = arbiter;
        _platform = platform;
        _fps = o.Fps;
        // Agents' own markers move constantly; never count them as screen changes.
        Hub.Ignore = cell => _arbiter.List().Any(c => Intersects(cell, new RectPx(c.Position.X, c.Position.Y, 240, 44)));
        Hub.SleepAfter = o.SleepAfter;
        _eyes = new FrameGrabber(Hub, platform, o.Fps, wanted: () => Hub.Wanted || Board is { } b && b.List().Any(j => !j.Final));
        try
        {
            _ui = platform.WatchUi((kind, info) => Hub.Add(kind, Describe(kind, info), info.Bounds is { } b ? new[] { b } : null, info), out var uiWhy);
            if (_ui is null) Log.Error($"UI events unavailable: {uiWhy}");
        }
        catch (Exception ex) { Log.Error($"UI events unavailable: {ex.Message}"); }

        var hands = new List<int>();
        for (var i = 1; i <= o.Hands; i++) hands.Add(arbiter.Acquire($"hand {i}", "#888888").Id);
        // Hands click straight into windows (each with its own pointer inside the app) when they can.
        _direct = platform.CreateDirect(out var directWhy);
        if (_direct is not null)
        {
            arbiter.Direct = _direct;
            foreach (var h in hands) arbiter.SetRoute(h, o.HandInput);
        }
        Log.Info(_direct is null ? $"Direct input unavailable: {directWhy} Hands use the shared cursor." : $"Direct input: {o.HandInput} for hands.");

        // Local sight: text and remembered images, read on the PC (no brain turn).
        var ocr = platform.CreateTextReader(out var ocrWhy);
        Finder = new ClaudeSkydive.Sight.Finder(platform.Screen, ocr, Hub, () => platform.Monitors().FirstOrDefault());
        Finder.Access = arbiter.Access?.Reader;
        // NVIDIA's hosted vision: only with a key AND share_screen, and only for what it is good at.
        try
        {
            var nv = ClaudeSkydive.Remote.NvidiaOptions.Load();
            if (nv.HasKey)
            {
                _nvidia = new ClaudeSkydive.Remote.NvidiaClient(nv);
                Remote = new ClaudeSkydive.Remote.RemoteVision(nv, _nvidia, platform.Encode);
                Finder.Remote = Remote;
                if (nv.ShareScreen && nv.Digest)
                    _digester = new ClaudeSkydive.Remote.Digester(Hub, Remote, platform.Render, platform.Monitors);
                Log.Info($"NVIDIA layer: {Remote.Status()}{(_digester is null ? "" : "; describing screen changes in words")}.");
            }
        }
        catch (Exception ex) { Log.Error($"NVIDIA layer off: {ex.Message}"); }
        Hub.Access = arbiter.Access?.Reader;
        Hub.Finder = Finder;
        arbiter.Finder = Finder;
        _sight = ocr is null ? $"images only ({ocrWhy})" : ocrWhy;
        Log.Info($"Local sight: {_sight}.");
        Board = new BoardScheduler(arbiter, Hub, hands, _decider, context: Context)
        {
            Routines = new RoutineStore(Path.Combine(o.Folder, "routines")),
        };
        var team = new TeamBoard();
        team.Said += text => Hub.Add(PerceptionEvent.Note, $"team: {text}");
        Board.Team = team;
        Folder = new LiveFolder(o.Folder, Hub, Board, Summary);
        Services = new LiveServices
        {
            Team = team,
            Eyes = Hub, Board = Board, Folder = Folder, Render = platform.Render, Finder = Finder, Access = arbiter.Access?.Reader, Remote = Remote, Digester = _digester,
            Monitors = platform.Monitors,
        };
        Log.Info($"Live pipeline: {hands.Count} hands, {o.Fps} fps, folder {Folder.Root}.");
        if (o.UseLaya) _ = Task.Run(() => LoadLaya(o.LayaDirectory));
    }

    private void LoadLaya(string? explicitDir)
    {
        try
        {
            var dir = FindCheckpoint(explicitDir);
            if (dir is null)
            {
                Log.Info("No Laya checkpoint found; downloading convaiinnovations/laya (about 843 MB, once).");
                using (var a = Laya.Agent.Load("convaiinnovations/laya", null!, null!, null!, null!)) dir = a.ModelDirectory;
            }
            var onnx = new[] { Path.Combine(dir, "onnx"), Path.Combine(ModelsRoot, "onnx") }.FirstOrDefault(Directory.Exists);
            string? Model(string f) => onnx is null ? null : File.Exists(Path.Combine(onnx, f)) ? Path.Combine(onnx, f) : null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _laya = new LayaDecider(new LayaOptions { CheckpointDirectory = dir, FastModel = Model("laya.int8.onnx"), ExactModel = Model("laya.onnx") });
            _decider.Set(_laya);
            Hub.Add(PerceptionEvent.Note, $"decision model ready: {_laya.Name}, loaded in {sw.ElapsedMilliseconds} ms");
            Log.Info($"Decision model: {_laya.Name} from {dir} ({sw.ElapsedMilliseconds} ms).");
        }
        catch (Exception ex)
        {
            Log.Error($"Laya could not load ({ex.Message}); jobs run only when posted as direct.");
            Hub.Add(PerceptionEvent.Note, "decision model unavailable: only direct jobs run");
        }
    }

    public static string ModelsRoot => Path.Combine(DaemonInfo.Directory, "models");

    private static string? FindCheckpoint(string? explicitDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string?>
        {
            explicitDir,
            Path.Combine(ModelsRoot, "laya"),
            Environment.GetEnvironmentVariable("LAYA_HOME") is { Length: > 0 } lh ? Path.Combine(lh, "convaiinnovations_laya") : null,
            Path.Combine(home, ".cache", "laya", "convaiinnovations_laya"),
        };
        var hf = Path.Combine(home, ".cache", "huggingface", "hub", "models--convaiinnovations--laya", "snapshots");
        if (Directory.Exists(hf)) candidates.AddRange(new DirectoryInfo(hf).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).Select(d => d.FullName));
        return candidates.FirstOrDefault(d => d is not null
            && File.Exists(Path.Combine(d, "rl_agent_config.json")) && File.Exists(Path.Combine(d, "tokenizer", "tokenizer.json")));
    }

    /// <summary>What the decision model is told about the current situation, besides the judgment.</summary>
    private string? Context()
    {
        var recent = Hub.EventsAfter(Math.Max(0, Hub.LatestSeq - 30)).Where(e => e.Ui is not null).TakeLast(3).ToList();
        return recent.Count == 0 ? null : string.Join("; ", recent.Select(e => e.Text));
    }

    private static string Describe(string kind, UiInfo i) =>
        $"{kind.Replace('_', ' ')}: {i.ControlType ?? "element"} '{i.Name ?? i.AutomationId ?? "?"}'" +
        (i.Window is { } w && w != i.Name ? $" in '{w}'" : "") + (i.Value is { } v ? $" = '{v}'" : "") + (i.Bounds is { } b ? $" at {b}" : "");

    private string Summary()
    {
        var sb = new StringBuilder();
        var jobs = Board.List();
        sb.AppendLine($"# claude-skydive live state  ({DateTime.Now:HH:mm:ss.fff})");
        sb.AppendLine();
        sb.AppendLine($"- decision model: {Board.DeciderName}");
        if (Board.Team is { } t && t.Areas().Count > 0) sb.AppendLine("- team:").AppendLine(t.Status(null));
        sb.AppendLine($"- hands: {string.Join(", ", Board.Hands)}; paused: {_arbiter.PauseReason ?? "no"}");
        sb.AppendLine($"- eyes: {_fps} frames/s, last grab took {_eyes.LastGrabMs:0} ms");
        sb.AppendLine($"- routines: {string.Join(", ", Board.Routines!.List().Select(r => $"{r.Name} ({r.Successes}/{r.Uses})"))}");
        sb.AppendLine($"- local sight: {_sight}; remembered images: {string.Join(", ", Finder.Templates())}");
        sb.AppendLine($"- NVIDIA layer: {Remote?.Status() ?? "off (no key)"}");
        sb.AppendLine($"- accessibility layer: {(_arbiter.Access is null ? "off" : $"{_platform.AccessibilityName} (ui actions, element targets, fallback for windows that refuse direct input)")}");
        sb.AppendLine($"- hands' input: {(_direct is null ? "shared cursor only" : string.Join(", ", Board.Hands.Select(h => $"{h}={_arbiter.RouteOf(h).ToString().ToLowerInvariant()}")))}");
        sb.AppendLine();
        sb.AppendLine("## Open jobs");
        foreach (var j in jobs.Where(j => !j.Final)) sb.AppendLine($"- {j.Id} [{j.State}] {Short(j.Judgment)}");
        sb.AppendLine();
        sb.AppendLine("## Needs a brain");
        foreach (var j in jobs.Where(j => j.State == JobState.NeedsBrain).TakeLast(10)) sb.AppendLine($"- {j.Id}: {j.Detail}");
        sb.AppendLine();
        sb.AppendLine("## Recently finished");
        foreach (var j in jobs.Where(j => j.Final && j.State != JobState.NeedsBrain).OrderBy(j => j.EndedAt).TakeLast(10))
            sb.AppendLine($"- {j.Id} [{j.State}] {j.Chosen}: {j.Detail}");
        sb.AppendLine();
        sb.AppendLine("## Latest events");
        foreach (var e in Hub.EventsAfter(Math.Max(0, Hub.LatestSeq - 20))) sb.AppendLine($"- {e.At:HH:mm:ss.fff} {e.Kind}: {e.Text}");
        return sb.ToString();
    }

    private static string Short(string s) => s.Length <= 100 ? s : s[..97] + "...";

    private static bool Intersects(RectPx a, RectPx b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    public void Dispose()
    {
        _digester?.Dispose();
        _eyes.Dispose();
        _nvidia?.Dispose();
        _ui?.Dispose();
        Folder.Dispose();
        Board.Dispose();
        _laya?.Dispose();
    }
}
