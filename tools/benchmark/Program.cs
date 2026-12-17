using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ClaudeSkydive;
using ClaudeSkydive.Access;
using ClaudeSkydive.Board;
using ClaudeSkydive.Decide;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Remote;
using ClaudeSkydive.Sight;
using ClaudeSkydive.Tests;

// Usage: benchmark [report.md] [--nvidia <folder with a.png>] [--turn-seconds 3]
var outPath = args.FirstOrDefault(a => a.EndsWith(".md"));
string? Arg(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
var turnSeconds = double.TryParse(Arg("--turn-seconds"), System.Globalization.CultureInfo.InvariantCulture, out var ts) ? ts : 3.0;
var report = new StringBuilder();
void Say(string s = "") { Console.WriteLine(s); report.AppendLine(s); }

Say("# Claude-Skydive benchmark");
Say();
Say($"Run {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC on {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} CPU threads, " +
    $"{RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}. No GPU.");
Say();
Say($"**Measured** = timed in this run. **Estimated** = brain (Claude) turns x {turnSeconds:0.#} s per turn, the one thing this machine cannot run.");

// ======================================================================== end to end
Say();
Say("## End to end: \"set Width to 926 in every app's Type Properties dialog\"");
Say();
Say("Each app: press Edit, wait for its dialog (opens after 200 ms), set Width, press OK, wait for it to close (100 ms).");
Say("Simulated desktop, 30 frames/s of eyes, real arbiter, board, playbooks and UI events.");
Say();
Say("| apps | way | brain turns | images sent to the brain (tokens) | local time (measured) | total with brain turns (estimated) | vs classic |");
Say("|---|---|---|---|---|---|---|");
var screenshotTokens = Tokens(ScreenMapping.Fit(new RectPx(0, 0, 3840, 2160), 1568, 1568));
const int LookTokens = 3000; // the default look budget: whole screen + close-ups of what changed
foreach (var apps in new[] { 4, 8 })
{
    var classic = await Classic(apps);
    var cursor = await Board(apps, hands: 4, access: false);
    var access = await Board(apps, hands: 8, access: true);
    Row(apps, "classic computer use: one action per turn, a screenshot each turn", classic.Turns, classic.Turns * screenshotTokens, classic.Local, null);
    var classicTotal = classic.Local + classic.Turns * turnSeconds;
    Row(apps, "board + playbooks, 4 hands on the shared cursor", 3, 2 * LookTokens, cursor.Local, classicTotal);
    Row(apps, "board + playbooks, 8 hands through accessibility", 3, 2 * LookTokens, access.Local, classicTotal);
    Row(apps, "the same + NVIDIA digests (the result look needs no image)", 3, LookTokens, access.Local, classicTotal);
}
void Row(int apps, string way, int turns, int tokens, double local, double? classicTotal)
{
    var total = local + turns * turnSeconds;
    Say($"| {apps} | {way} | {turns} | {tokens:N0} | {local:0.00} s | {total:0.0} s | {(classicTotal is { } c ? $"{c / total:0.0}x faster" : "-")} |");
}
var lay = Environment.GetEnvironmentVariable("LAYA_CHECKPOINT");
if (lay is not null && Directory.Exists(lay))
{
    var onnx = Environment.GetEnvironmentVariable("LAYA_ONNX_DIR") is { } od && File.Exists(Path.Combine(od, "laya.onnx")) ? Path.Combine(od, "laya.onnx") : null;
    using var decider = new LayaDecider(new LayaOptions { CheckpointDirectory = lay, ExactModel = onnx, UseGpu = false });
    await decider.DecideAsync(new[] { new DecisionRequest("warm up", new (string, string?)[] { ("a", null), ("b", null) }) }, default);
    var decided = await Board(8, hands: 8, access: true, decider);
    var done = decided.Jobs.Count(j => j.State == JobState.Done);
    Say($"| 8 | 8 hands through accessibility, each job decided by Laya on this CPU ({done}/8 done) | 3 | 6,000 | {decided.Local:0.00} s | {decided.Local + 3 * turnSeconds:0.0} s | - |");
}
Say();
Say("The brain's turns dominate. The board's local time is mostly the apps' own 200 ms + 100 ms dialog delays, run side by side.");

// ======================================================================== reactions
Say();
Say("## Reactions (measured)");
Say();
var reaction = await PrePostedReaction();
Say($"- A pre-posted job acts **{(reaction.React < 1 ? "under 1" : reaction.React.ToString("0"))} ms** after its dialog appears (no brain turn in between). Dialog to Width set: {reaction.Fill:0} ms.");
var wake = await PlaybookWake();
Say($"- A playbook's wait ends **{wake:0} ms** after a 300 ms dialog opens (it reacts to the UI event itself, not to polling).");

// ======================================================================== parts
Say();
Say("## Parts (measured on this machine)");
Say();
Say("| part | median | notes |");
Say("|---|---|---|");
var click = await ClickCost();
Say($"| one real-cursor click, end to end through the arbiter | {click:0.0} ms | 12 ms button hold + 15 ms settle by default; hands queue for it |");
var ax = await AccessCost();
Say($"| one accessibility action (set a field) | {ax.One:0.0} ms | + the app's own answer time (simulated 5 ms); {ax.Parallel} at once took {ax.ParallelMs:0} ms |");
var (ingest, w, h) = IngestCost();
Say($"| eyes: change detection per frame ({w}x{h}) | {ingest:0.00} ms | at 15 frames/s that is {ingest * 15 / 10:0.0}% of one core |");
var tpl = TemplateCost();
Say($"| find a remembered icon on a 1920x1080 screen | {tpl:0.0} ms | coarse-to-fine image matching |");
var plan = PlanCost();
Say($"| plan a look's close-ups | {plan:0.000} ms | |");
var laya = await LayaCost();
foreach (var l in laya) Say(l);

// ======================================================================== nvidia
if (Arg("--nvidia") is { } folder)
{
    Say();
    Say("## NVIDIA layer (measured live, free tier)");
    Say();
    foreach (var l in await NvidiaCost(folder)) Say(l);
}

Say();
Say("## Not measured here");
Say();
Say("- Real Windows / macOS capture, OCR, clicks into apps and the accessibility round trip: they need the real machine (`skydived --selftest` prints them).");
Say($"- The brain's own turn: estimated at {turnSeconds:0.#} s (look, think, answer). Re-run with `--turn-seconds N` to see other values.");
if (outPath is not null) File.WriteAllText(outPath, report.ToString());
return 0;

// ======================================================================== scenarios

static int Tokens(ScreenMapping m) => m.ImageWidth * m.ImageHeight / 750;

static async Task<(int Turns, double Local)> Classic(int apps)
{
    var hub = new PerceptionHub();
    using var sim = new SimDesktop(hub, apps);
    using var arbiter = new Arbiter(sim, new ArbiterOptions { QueueTimeout = TimeSpan.FromSeconds(30) });
    var c = arbiter.Acquire("agent").Id;
    var turns = 0;
    var sw = Stopwatch.StartNew();
    foreach (var a in sim.Apps)
    {
        await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Button).X, Y = SimDesktop.Center(a.Button).Y }); turns++;
        await hub.WaitAsync(new WatchCondition[] { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = $"Properties {a.Index}" } }, TimeSpan.FromSeconds(5), DateTime.MinValue, 0);
        await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Field).X, Y = SimDesktop.Center(a.Field).Y }); turns++;
        await arbiter.RunAsync(c, new TypeGesture { Text = "926" }); turns++;
        await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Ok).X, Y = SimDesktop.Center(a.Ok).Y }); turns++;
        await Task.Delay(150); turns++; // a look to see it closed
    }
    var local = sw.Elapsed.TotalSeconds;
    if (sim.Apps.Any(a => a.Value != "926")) throw new Exception("classic run did not finish the task");
    return (turns, local);
}

static async Task<(double Local, IReadOnlyList<JobStatus> Jobs)> Board(int apps, int hands, bool access, IDecider? decider = null)
{
    var hub = new PerceptionHub();
    using var sim = new SimDesktop(hub, apps);
    using var arbiter = new Arbiter(sim, new ArbiterOptions { QueueTimeout = TimeSpan.FromSeconds(30) });
    if (access) arbiter.Access = new AccessInput(new SimAccess(sim, latencyMs: 5));
    var ids = Enumerable.Range(1, hands).Select(i => arbiter.Acquire($"hand {i}").Id).ToList();
    using var board = new BoardScheduler(arbiter, hub, ids, decider ?? new DirectOnlyDecider());
    var sw = Stopwatch.StartNew();
    board.Post(sim.Apps.Select(a => new JobSpec
    {
        Id = $"edit{a.Index}", Judgment = $"The Width of the door type in app {a.Index} is 826 but must be 926: change it to 926.",
        Direct = decider is null, Lane = $"app{a.Index}",
        Options = new() { new JobOption { Name = "set_width", Description = "set the Width to 926", Run = access ? AccessPlaybook(a) : PointerPlaybook(a) } },
    }).ToList());
    while (board.List().Any(j => !j.Final) && sw.ElapsedMilliseconds < 30_000) await Task.Delay(2);
    var local = sw.Elapsed.TotalSeconds;
    var jobs = board.List();
    if (decider is null && (jobs.Any(j => j.State != JobState.Done) || sim.Apps.Any(a => a.Value != "926")))
        throw new Exception("board run did not finish: " + string.Join("; ", jobs.Where(j => j.State != JobState.Done).Select(j => $"{j.Id} {j.State} {j.Detail}")));
    return (local, jobs);
}

static Playbook PointerPlaybook(SimDesktop.App a)
{
    PointPx B = SimDesktop.Center(a.Button), F = SimDesktop.Center(a.Field), O = SimDesktop.Center(a.Ok);
    var name = $"Type Properties {a.Index}";
    return new Playbook
    {
        Steps =
        {
            new PlayStep { Do = new ClickGesture { X = B.X, Y = B.Y } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = name } }, TimeoutMs = 3000 },
            new PlayStep { Do = new SequenceGesture { Steps = { new ClickGesture { X = F.X, Y = F.Y }, new TypeGesture { Text = "926" } } } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.Value, ValueContains = "926", WindowContains = name } }, TimeoutMs = 2000 },
            new PlayStep { Do = new ClickGesture { X = O.X, Y = O.Y } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.WindowClosed, NameContains = name } }, TimeoutMs = 3000 },
        },
    };
}

static Playbook AccessPlaybook(SimDesktop.App a)
{
    var name = $"Type Properties {a.Index}";
    return new Playbook
    {
        Steps =
        {
            new PlayStep { Do = new UiGesture { Element = new UiQuery { Id = $"edit{a.Index}" } } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = name } }, TimeoutMs = 3000 },
            new PlayStep { Do = new UiGesture { Element = new UiQuery { Id = $"width{a.Index}" }, Action = UiAction.SetValue, Value = "926" } },
            new PlayStep { Do = new UiGesture { Element = new UiQuery { Id = $"ok{a.Index}" } } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.WindowClosed, NameContains = name } }, TimeoutMs = 3000 },
        },
    };
}

static async Task<(double React, double Fill)> PrePostedReaction()
{
    var samples = new List<(double, double)>();
    for (var run = 0; run < 5; run++)
    {
        var hub = new PerceptionHub();
        using var sim = new SimDesktop(hub, 1, openDelayMs: 250);
        using var arbiter = new Arbiter(sim, new ArbiterOptions { QueueTimeout = TimeSpan.FromSeconds(30) });
        var hands = new[] { arbiter.Acquire("hand 1").Id, arbiter.Acquire("hand 2").Id };
        using var board = new BoardScheduler(arbiter, hub, hands, new DirectOnlyDecider());
        var a = sim.Apps[0];
        DateTime opened = default, running = default, filled = default;
        hub.EventAdded += e => { if (e.Kind == UiKinds.WindowOpened) opened = e.At; if (e.Kind == UiKinds.Value) filled = e.At; };
        board.Changed += s => { if (s.Id == "fill" && s.State == JobState.Running && running == default) running = DateTime.UtcNow; };
        PointPx F = SimDesktop.Center(a.Field), O = SimDesktop.Center(a.Ok), B = SimDesktop.Center(a.Button);
        board.Post(new[]
        {
            new JobSpec { Id = "fill", Judgment = "fill the width once the dialog is up", Direct = true,
                When = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Type Properties 0" },
                Options = new() { new JobOption { Name = "fill", Do = new SequenceGesture { Steps = { new ClickGesture { X = F.X, Y = F.Y }, new TypeGesture { Text = "926" }, new ClickGesture { X = O.X, Y = O.Y } } } } } },
            new JobSpec { Id = "open", Judgment = "open the dialog", Direct = true,
                Options = new() { new JobOption { Name = "click", Do = new ClickGesture { X = B.X, Y = B.Y } } } },
        });
        var sw = Stopwatch.StartNew();
        while (board.List().Any(j => !j.Final) && sw.ElapsedMilliseconds < 5000) await Task.Delay(2);
        samples.Add(((running - opened).TotalMilliseconds, (filled - opened).TotalMilliseconds));
    }
    return (Median(samples.Select(s => s.Item1)), Median(samples.Select(s => s.Item2)));
}

static async Task<double> PlaybookWake()
{
    var samples = new List<double>();
    for (var run = 0; run < 5; run++)
    {
        var hub = new PerceptionHub();
        using var sim = new SimDesktop(hub, 1, openDelayMs: 300);
        using var arbiter = new Arbiter(sim, new ArbiterOptions { QueueTimeout = TimeSpan.FromSeconds(30) });
        var hand = arbiter.Acquire("hand").Id;
        var runner = new PlaybookRunner(arbiter, hub, new DirectOnlyDecider(), new DecisionPolicy(), () => null);
        var r = await runner.RunAsync(hand, PointerPlaybook(sim.Apps[0]), "edit", CancellationToken.None);
        var line = r.Trace.First(t => t.Contains("saw"));
        samples.Add(double.Parse(System.Text.RegularExpressions.Regex.Match(line, @"after (\d+) ms").Groups[1].Value) - 300);
    }
    return Math.Max(0, Median(samples));
}

// ======================================================================== parts

static async Task<double> ClickCost()
{
    using var arbiter = new Arbiter(new NullBackend());
    var c = arbiter.Acquire("x").Id;
    for (var i = 0; i < 5; i++) await arbiter.RunAsync(c, new ClickGesture { X = 10, Y = 10 });
    var ms = new List<double>();
    for (var i = 0; i < 40; i++)
    {
        var sw = Stopwatch.StartNew();
        await arbiter.RunAsync(c, new ClickGesture { X = 10 + i, Y = 10 });
        ms.Add(sw.Elapsed.TotalMilliseconds);
    }
    return Median(ms);
}

static async Task<(double One, int Parallel, double ParallelMs)> AccessCost()
{
    var hub = new PerceptionHub();
    using var sim = new SimDesktop(hub, 8, openDelayMs: 0);
    foreach (var a in sim.Apps) sim.InvokeEdit(a);
    await Task.Delay(100);
    var access = new AccessInput(new SimAccess(sim, latencyMs: 5));
    var ms = new List<double>();
    for (var i = 0; i < 20; i++)
    {
        var sw = Stopwatch.StartNew();
        await access.RunAsync(new UiGesture { Element = new UiQuery { Id = "width0" }, Action = UiAction.SetValue, Value = $"{i}" }, default);
        ms.Add(sw.Elapsed.TotalMilliseconds);
    }
    var all = Stopwatch.StartNew();
    await Task.WhenAll(sim.Apps.Select(a => access.RunAsync(new UiGesture { Element = new UiQuery { Id = $"width{a.Index}" }, Action = UiAction.SetValue, Value = "926" }, default)));
    return (Median(ms), sim.Apps.Count, all.Elapsed.TotalMilliseconds);
}

static (double Ms, int W, int H) IngestCost()
{
    var t = new ChangeTracker(cell: 8);
    const int w = 960, h = 540;
    var rnd = new Random(1);
    var frames = Enumerable.Range(0, 60).Select(i =>
    {
        var bgr = new byte[w * h * 3];
        Array.Fill(bgr, (byte)60);
        var x0 = rnd.Next(0, w - 80); var y0 = rnd.Next(0, h - 40);
        for (var y = y0; y < y0 + 40; y++) for (var x = x0; x < x0 + 80; x++) bgr[(y * w + x) * 3] = 250;
        return new Frame(i, DateTime.UtcNow.AddMilliseconds(i * 66), w, h, bgr, new RectPx(0, 0, 3840, 2160));
    }).ToList();
    var ms = new List<double>();
    foreach (var f in frames) { var sw = Stopwatch.StartNew(); t.Ingest(f); ms.Add(sw.Elapsed.TotalMilliseconds); }
    return (Median(ms.Skip(5)), w, h);
}

static double TemplateCost()
{
    const int w = 1920, h = 1080;
    var bgr = new byte[w * h * 3];
    var rnd = new Random(2);
    for (var i = 0; i < bgr.Length; i++) bgr[i] = (byte)(60 + rnd.Next(0, 6));
    void Icon(int x0, int y0)
    {
        for (var y = 0; y < 32; y++) for (var x = 0; x < 32; x++)
        {
            var on = (x - 16) * (x - 16) + (y - 16) * (y - 16) is > 100 and < 200 || x == y;
            if (on) { var p = ((y0 + y) * w + x0 + x) * 3; bgr[p] = bgr[p + 1] = bgr[p + 2] = 230; }
        }
    }
    Icon(1500, 700);
    var screen = new ScreenImage(new RectPx(0, 0, w, h), bgr);
    var crop = new byte[32 * 32 * 3];
    for (var y = 0; y < 32; y++) Buffer.BlockCopy(bgr, ((700 + y) * w + 1500) * 3, crop, y * 32 * 3, 32 * 3);
    var tpl = new Template("icon", new ScreenImage(new RectPx(1500, 700, 32, 32), crop));
    var ms = new List<double>();
    for (var i = 0; i < 8; i++)
    {
        var sw = Stopwatch.StartNew();
        var found = TemplateMatcher.Find(tpl, screen);
        ms.Add(sw.Elapsed.TotalMilliseconds);
        if (found.Count == 0) throw new Exception("template not found");
    }
    return Median(ms.Skip(1));
}

static double PlanCost()
{
    var changed = Enumerable.Range(0, 6).Select(i => new RectPx(100 + i * 500, 200 + i * 200, 300, 200)).ToList();
    var ms = new List<double>();
    for (var i = 0; i < 200; i++)
    {
        var sw = Stopwatch.StartNew();
        ClipPlanner.Plan(new RectPx(0, 0, 3840, 2160), changed, Array.Empty<RectPx>(), 3000);
        ms.Add(sw.Elapsed.TotalMilliseconds);
    }
    return Median(ms.Skip(20));
}

static async Task<List<string>> LayaCost()
{
    var lines = new List<string>();
    var checkpoint = Environment.GetEnvironmentVariable("LAYA_CHECKPOINT");
    var onnxDir = Environment.GetEnvironmentVariable("LAYA_ONNX_DIR");
    if (checkpoint is null || !Directory.Exists(checkpoint))
    {
        lines.Add("| decision model (Laya) | - | not measured: set LAYA_CHECKPOINT (and LAYA_ONNX_DIR) to the model files |");
        return lines;
    }
    var exact = onnxDir is null ? null : Path.Combine(onnxDir, "laya.onnx");
    var load = Stopwatch.StartNew();
    using var laya = new LayaDecider(new LayaOptions { CheckpointDirectory = checkpoint, ExactModel = exact is not null && File.Exists(exact) ? exact : null, UseGpu = false });
    var loadMs = load.ElapsedMilliseconds;
    DecisionRequest Req(int i) => new($"Judgment: door D-{i} needs fire rating FD30S; it shows FD60.",
        new (string, string?)[] { ("set_rating", "type FD30S into the Fire Rating field"), ("leave", "it is already right"), ("ask", "unclear") });
    await laya.DecideAsync(new[] { Req(0) }, default); // warm up
    var one = new List<double>();
    for (var i = 0; i < 8; i++) { var sw = Stopwatch.StartNew(); await laya.DecideAsync(new[] { Req(i) }, default); one.Add(sw.Elapsed.TotalMilliseconds); }
    var eight = new List<double>();
    for (var i = 0; i < 4; i++) { var sw = Stopwatch.StartNew(); await laya.DecideAsync(Enumerable.Range(0, 8).Select(Req).ToList(), default); eight.Add(sw.Elapsed.TotalMilliseconds); }
    lines.Add($"| decision model (Laya, {laya.Name}): 1 job | {Median(one):0} ms | CPU only here; loaded in {loadMs} ms |");
    lines.Add($"| decision model: 8 jobs in one batch | {Median(eight):0} ms | {Median(eight) / 8:0} ms per job; a GPU (DirectML / Core ML) is expected to be many times faster |");
    return lines;
}

static async Task<List<string>> NvidiaCost(string folder)
{
    var lines = new List<string> { "| role | median | runs |", "|---|---|---|" };
    var o = NvidiaOptions.Load();
    o.ApiKey ??= "proxy-supplied";
    o.ShareScreen = true;
    using var client = new NvidiaClient(o);
    var vision = new RemoteVision(o, client, (_, _, _, _, _) => throw new NotSupportedException());
    var png = File.ReadAllBytes(Path.Combine(folder, "a.png"));
    var screen = new RectPx(0, 0, 1920, 1080);
    var plan = new ClipPlan(screen, ScreenMapping.Fit(screen, 1920, 1080), 1920, 1080, Array.Empty<ClipCrop>());
    async Task Time(string name, Func<Task> call, int runs = 3)
    {
        var ms = new List<double>();
        string? error = null;
        for (var i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            try { await call(); ms.Add(sw.Elapsed.TotalMilliseconds); }
            catch (Exception ex) { error = ex.Message; }
        }
        lines.Add(ms.Count == 0 ? $"| {name} | failed | {error} |" : $"| {name} | {Median(ms):0} ms | {ms.Count} of {runs} |");
    }
    await Time($"describe a screen ({await vision.ModelForAsync(RemoteVision.Describe, default)})", () => vision.DescribeAsync(png, "image/png", plan, Array.Empty<PerceptionEvent>(), default));
    await Time($"locate by description ({await vision.ModelForAsync(RemoteVision.Locate, default)})", () => vision.LocateAsync("the Cancel button of the dialog", png, "image/png", 1920, 1080, screen, default));
    await Time($"check a statement ({await vision.ModelForAsync(RemoteVision.Check, default)})", () => vision.CheckAsync("a dialog asks whether to save changes", png, "image/png", default));
    await Time("read text (baidu/paddleocr)", () => client.OcrAsync("baidu/paddleocr", png, 1920, 1080, default));
    return lines;
}

static double Median(IEnumerable<double> values)
{
    var v = values.OrderBy(x => x).ToList();
    return v.Count == 0 ? double.NaN : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
}

/// <summary>Input that goes nowhere instantly: what is left is the arbiter's own cost and its timings.</summary>
sealed class NullBackend : IInputBackend
{
    private PointPx _p;
    public string Name => "null";
    public bool DevicePerCursor => true;
    public int MaxCursors => 8;
    public RectPx VirtualScreen => new(0, 0, 3840, 2160);
    public void MovePointer(int cursor, PointPx to) => _p = to;
    public PointPx GetPointer() => _p;
    public void SetButtons(int cursor, PointPx at, Buttons buttons) { }
    public void Wheel(int cursor, PointPx at, int vertical, int horizontal) { }
    public void Key(ushort vk, bool down) { }
    public void Text(string text) { }
}

/// <summary>The simulated apps' accessibility layer: Edit and OK buttons, the Width field; each call takes the app latencyMs to answer.</summary>
sealed class SimAccess : IAccessibility
{
    private readonly SimDesktop _sim;
    private readonly int _latency;
    public SimAccess(SimDesktop sim, int latencyMs) { _sim = sim; _latency = latencyMs; }

    private IEnumerable<UiElement> All()
    {
        foreach (var a in _sim.Apps)
        {
            yield return new UiElement { Id = $"edit{a.Index}", Name = "Edit", Role = "button", Bounds = a.Button, Actions = new[] { UiAction.Invoke }, Window = $"App {a.Index}" };
            if (!_sim.IsOpen(a)) continue;
            yield return new UiElement { Id = $"width{a.Index}", Name = "Width", Role = "edit", Bounds = a.Field, Value = a.Value, Actions = new[] { UiAction.SetValue }, Window = $"Type Properties {a.Index}" };
            yield return new UiElement { Id = $"ok{a.Index}", Name = "OK", Role = "button", Bounds = a.Ok, Actions = new[] { UiAction.Invoke }, Window = $"Type Properties {a.Index}" };
        }
    }

    public async Task<UiElement?> ElementAtAsync(PointPx p, UiAction? able, CancellationToken ct)
    {
        await Task.Delay(_latency, ct);
        return All().FirstOrDefault(e => e.Bounds!.Value.Contains(p));
    }

    public async Task<IReadOnlyList<UiElement>> FindAllAsync(UiQuery q, RectPx? region, int max, CancellationToken ct)
    {
        await Task.Delay(_latency, ct);
        return All().Where(q.Matches).Take(max).ToList();
    }

    public Task<UiTree> TreeAsync(UiQuery? root, RectPx? region, int depth, int max, CancellationToken ct) =>
        Task.FromResult(new UiTree(All().Select(e => new UiNode(0, e)).ToList(), false));

    public Task<UiElement?> FocusedAsync(CancellationToken ct) => Task.FromResult<UiElement?>(null);

    public async Task<UiElement> DoAsync(UiElement e, UiAction action, string? value, CancellationToken ct)
    {
        await Task.Delay(_latency, ct);
        var a = _sim.Apps[int.Parse(new string(e.Id.Where(char.IsDigit).ToArray()))];
        var ok = e.Id.StartsWith("edit") ? Invoke(() => _sim.InvokeEdit(a))
               : e.Id.StartsWith("width") ? _sim.SetWidth(a, value ?? "")
               : _sim.InvokeOk(a);
        if (!ok) throw new NotAccessibleException($"{e.Describe} is not there now.");
        return e;
    }

    private static bool Invoke(Action a) { a(); return true; }
}
