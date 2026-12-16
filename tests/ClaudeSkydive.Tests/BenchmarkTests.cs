using System.Diagnostics;
using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;
using Xunit.Abstractions;

namespace ClaudeSkydive.Tests;

/// <summary>
/// The same task done two ways on the simulated desktop: change Width to 926 in N apps' Type
/// Properties dialogs. The brain's thinking time is not simulated by sleeping: it is counted as
/// turns x seconds-per-turn and reported separately from the measured local execution time.
/// </summary>
public class BenchmarkTests
{
    private readonly ITestOutputHelper _out;
    public BenchmarkTests(ITestOutputHelper output) => _out = output;

    private const int Apps = 6;
    private const double SecondsPerBrainTurn = 3.0; // a typical computer-use turn: look, think, answer

    private static ArbiterOptions Defaults => new() { QueueTimeout = TimeSpan.FromSeconds(30) };

    [Fact]
    public async Task Playbooks_and_parallel_hands_beat_the_one_action_per_turn_loop()
    {
        // --- Baseline: classic computer use. One cursor, one action per brain turn, a look between each.
        var baselineTurns = 0;
        var baselineExec = Stopwatch.StartNew();
        {
            var hub = new PerceptionHub();
            using var sim = new SimDesktop(hub, Apps);
            using var arbiter = new Arbiter(sim, Defaults);
            var c = arbiter.Acquire("agent").Id;
            foreach (var a in sim.Apps)
            {
                // turn: click Edit; turn: (sees dialog) click Width; turn: type; turn: click OK; turn: check it closed
                await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Button).X, Y = SimDesktop.Center(a.Button).Y }); baselineTurns++;
                await hub.WaitAsync(new WatchCondition[] { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = $"Properties {a.Index}" } }, TimeSpan.FromSeconds(5), DateTime.MinValue, 0);
                await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Field).X, Y = SimDesktop.Center(a.Field).Y }); baselineTurns++;
                await arbiter.RunAsync(c, new TypeGesture { Text = "926" }); baselineTurns++;
                await arbiter.RunAsync(c, new ClickGesture { X = SimDesktop.Center(a.Ok).X, Y = SimDesktop.Center(a.Ok).Y }); baselineTurns++;
                await Task.Delay(150); baselineTurns++;
            }
            baselineExec.Stop();
            Assert.All(sim.Apps, a => Assert.Equal("926", a.Value));
        }

        // --- Pipeline: one look, one post of N playbook jobs, hands run them in parallel, one look at the results.
        var pipelineTurns = 0;
        var pipelineExec = Stopwatch.StartNew();
        TimeSpan reactionWorst = TimeSpan.Zero;
        {
            var hub = new PerceptionHub();
            using var sim = new SimDesktop(hub, Apps);
            using var arbiter = new Arbiter(sim, Defaults);
            var hands = Enumerable.Range(1, 4).Select(i => arbiter.Acquire($"hand {i}").Id).ToList();
            using var board = new BoardScheduler(arbiter, hub, hands, new DirectOnlyDecider());
            pipelineTurns++; // look
            pipelineTurns++; // post jobs
            board.Post(sim.Apps.Select(a => new JobSpec
            {
                Id = $"edit{a.Index}", Judgment = $"set Width to 926 in app {a.Index}", Direct = true, Lane = $"app{a.Index}",
                Options = new() { new JobOption { Name = "edit", Run = EditPlaybook(a) } },
            }).ToList());
            var sw = Stopwatch.StartNew();
            while (board.List().Any(j => !j.Final) && sw.ElapsedMilliseconds < 20_000) await Task.Delay(5);
            pipelineExec.Stop();
            pipelineTurns++; // look at results
            var jobs = board.List();
            Assert.All(jobs, j => Assert.True(j.State == JobState.Done, $"{j.Id}: {j.State} {j.Detail}"));
            Assert.All(sim.Apps, a => Assert.Equal("926", a.Value));
            Assert.All(sim.Apps, a => Assert.Equal(1, a.Edits));
            // How quickly the playbooks reacted once the dialog was really open.
            reactionWorst = TimeSpan.FromMilliseconds(jobs.Max(j => j.RunMs ?? 0) / 1.0);
        }

        double baselineTotal = baselineExec.Elapsed.TotalSeconds + baselineTurns * SecondsPerBrainTurn;
        double pipelineTotal = pipelineExec.Elapsed.TotalSeconds + pipelineTurns * SecondsPerBrainTurn;
        _out.WriteLine($"Task: Width -> 926 in {Apps} dialogs (open 200 ms, close 100 ms), brain turn = {SecondsPerBrainTurn} s");
        _out.WriteLine($"  one action per turn : {baselineTurns,3} turns + {baselineExec.Elapsed.TotalSeconds,5:0.00} s local = {baselineTotal,6:0.0} s");
        _out.WriteLine($"  playbooks + 4 hands : {pipelineTurns,3} turns + {pipelineExec.Elapsed.TotalSeconds,5:0.00} s local = {pipelineTotal,6:0.0} s");
        _out.WriteLine($"  speed-up: {baselineTotal / pipelineTotal:0.0}x (longest single job {reactionWorst.TotalMilliseconds:0} ms)");

        Assert.True(baselineTotal / pipelineTotal > 5, $"expected a large speed-up, got {baselineTotal / pipelineTotal:0.0}x");
        Assert.True(pipelineExec.Elapsed < TimeSpan.FromSeconds(5), $"local execution took {pipelineExec.Elapsed}");
    }

    [Fact]
    public async Task A_playbook_reacts_to_a_dialog_within_a_few_frames()
    {
        var hub = new PerceptionHub();
        using var sim = new SimDesktop(hub, 1, openDelayMs: 300);
        using var arbiter = new Arbiter(sim, Defaults);
        var hand = arbiter.Acquire("hand").Id;
        var a = sim.Apps[0];
        var opened = DateTime.MinValue;
        hub.EventAdded += e => { if (e.Kind == UiKinds.WindowOpened) opened = e.At; };
        var firstActionAfter = DateTime.MinValue;
        var runner = new PlaybookRunner(arbiter, hub, new DirectOnlyDecider(), new DecisionPolicy(), () => null);
        var r = await runner.RunAsync(hand, EditPlaybook(a), "edit", CancellationToken.None);
        Assert.Equal(JobState.Done, r.State);
        // The wait step ends on the UI event itself; the next click follows within the arbiter's settle.
        var waitLine = r.Trace.First(t => t.Contains("saw"));
        _out.WriteLine(string.Join("\n", r.Trace));
        var ms = int.Parse(System.Text.RegularExpressions.Regex.Match(waitLine, @"after (\d+) ms").Groups[1].Value);
        Assert.InRange(ms, 250, 450); // the dialog took 300 ms to open; the wait noticed it at once
    }

    [Fact]
    public async Task Pre_posted_jobs_fire_the_moment_their_situation_appears()
    {
        var hub = new PerceptionHub();
        using var sim = new SimDesktop(hub, 1, openDelayMs: 250);
        using var arbiter = new Arbiter(sim, Defaults);
        var hands = new[] { arbiter.Acquire("hand 1").Id, arbiter.Acquire("hand 2").Id };
        using var board = new BoardScheduler(arbiter, hub, hands, new DirectOnlyDecider());
        var a = sim.Apps[0];
        PointPx F = SimDesktop.Center(a.Field), O = SimDesktop.Center(a.Ok), B = SimDesktop.Center(a.Button);
        board.Post(new[]
        {
            // Posted first, but only runs once the dialog exists.
            new JobSpec { Id = "fill", Judgment = "fill the width once the dialog is up", Direct = true,
                When = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Type Properties 0" },
                Options = new() { new JobOption { Name = "fill", Do = new SequenceGesture { Steps = { new ClickGesture { X = F.X, Y = F.Y }, new TypeGesture { Text = "926" }, new ClickGesture { X = O.X, Y = O.Y } } } } } },
            new JobSpec { Id = "never", Judgment = "dismiss a warning if one appears", Direct = true, WhenTimeoutMs = 600,
                When = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Warning" },
                Options = new() { new JobOption { Name = "ok", Do = new KeysGesture { Combo = "enter" } } } },
            new JobSpec { Id = "open", Judgment = "open the dialog", Direct = true,
                Options = new() { new JobOption { Name = "click", Do = new ClickGesture { X = B.X, Y = B.Y } } } },
        });
        var sw = Stopwatch.StartNew();
        while (board.List().Any(j => !j.Final) && sw.ElapsedMilliseconds < 5000) await Task.Delay(5);
        var jobs = board.List().ToDictionary(j => j.Id);
        Assert.Equal(JobState.Done, jobs["fill"].State);
        Assert.Equal(JobState.Skipped, jobs["never"].State);
        Assert.Equal("926", a.Value);
        _out.WriteLine($"opened + filled + closed in {sw.ElapsedMilliseconds} ms (dialog open delay 250 ms)");
        Assert.True(sw.ElapsedMilliseconds < 1500);
    }

    /// <summary>Click Edit, wait for the dialog, set Width, press OK, wait for it to close - or hand back if something else happens.</summary>
    internal static Playbook EditPlaybook(SimDesktop.App a)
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
                new PlayStep { When = new() { new PlayBranch { If = new UiCondition { Kind = UiKinds.WindowClosed, NameContains = name }, Go = "done" } },
                    TimeoutMs = 3000, Else = "ask" },
                new PlayStep { Id = "ask", End = "ask", Say = "the dialog did not close" },
            },
        };
    }
}
