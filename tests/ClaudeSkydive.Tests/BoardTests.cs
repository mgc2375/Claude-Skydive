using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

/// <summary>Answers from a script: the option to pick and its probability, per judgment keyword.</summary>
internal sealed class ScriptedDecider : IDecider
{
    private readonly Func<DecisionRequest, (string Choice, double P)> _pick;
    public int Calls;
    public int Delay;
    public ScriptedDecider(Func<DecisionRequest, (string, double)> pick) => _pick = pick;
    public string Name => "scripted";
    public async Task<IReadOnlyList<Decision>> DecideAsync(IReadOnlyList<DecisionRequest> requests, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        if (Delay > 0) await Task.Delay(Delay, ct);
        return requests.Select(r =>
        {
            var (c, p) = _pick(r);
            var probs = r.Options.ToDictionary(o => o.Name, o => o.Name == c ? p : (1 - p) / Math.Max(1, r.Options.Count - 1));
            return new Decision(c, probs, p, Name, 1);
        }).ToList();
    }
}

public class BoardTests
{
    private static readonly ArbiterOptions Fast = new() { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0, DragStepMs = 0 };

    private sealed class Rig : IDisposable
    {
        public FakeBackend Backend { get; } = new() { MaxCursors = 6 };
        public Arbiter Arbiter { get; }
        public PerceptionHub Eyes { get; } = new();
        public BoardScheduler Board { get; }
        public Rig(IDecider decider, int hands = 3, DecisionPolicy? policy = null)
        {
            Arbiter = new Arbiter(Backend, Fast);
            var ids = Enumerable.Range(1, hands).Select(i => Arbiter.Acquire($"hand {i}").Id).ToList();
            Board = new BoardScheduler(Arbiter, Eyes, ids, decider, policy);
        }
        public async Task<JobStatus> Until(string id, int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var s = Board.List().First(j => j.Id == id);
                if (s.Final) return s;
                await Task.Delay(10);
            }
            throw new TimeoutException($"job {id} did not finish: {Board.List().First(j => j.Id == id).State}");
        }
        public void Dispose() { Board.Dispose(); Arbiter.Dispose(); }
    }

    private static JobSpec Job(string id, string judgment, params (string Name, int X, bool Destructive)[] options) => new()
    {
        Id = id, Judgment = judgment,
        Options = options.Select(o => new JobOption { Name = o.Name, Do = new ClickGesture { X = o.X, Y = 10 }, Destructive = o.Destructive }).ToList(),
    };

    private static ScriptedDecider Picks(string choice, double p) => new(_ => (choice, p));

    [Fact]
    public async Task The_model_picks_the_option_and_a_hand_does_it()
    {
        using var rig = new Rig(new ScriptedDecider(r => r.State.Contains("move") ? ("move", 0.95) : ("set", 0.95)));
        rig.Board.Post(new[] { Job("a", "door D-3 is in the wrong place: move it", ("set", 100, false), ("move", 200, false)) });
        var s = await rig.Until("a");
        Assert.Equal(JobState.Done, s.State);
        Assert.Equal("move", s.Chosen);
        Assert.Contains(rig.Backend.Events, e => e.EndsWith("move 200,10"));
        Assert.DoesNotContain(rig.Backend.Events, e => e.EndsWith("move 100,10"));
    }

    [Fact]
    public async Task Several_jobs_run_at_once_on_different_hands_from_one_decision_batch()
    {
        var decider = Picks("go", 0.99);
        decider.Delay = 50;
        using var rig = new Rig(decider, hands: 3);
        rig.Board.Post(Enumerable.Range(1, 3).Select(i => Job($"j{i}", $"job {i}", ("go", i * 100, false))).ToList());
        var done = await Task.WhenAll(new[] { "j1", "j2", "j3" }.Select(id => rig.Until(id)));
        Assert.All(done, s => Assert.Equal(JobState.Done, s.State));
        Assert.Equal(3, done.Select(s => s.Hand).Distinct().Count());
        Assert.Equal(1, decider.Calls);
    }

    [Fact]
    public async Task After_and_lane_keep_order()
    {
        using var rig = new Rig(Picks("go", 0.99), hands: 3);
        rig.Board.Post(new[]
        {
            Job("open", "open the dialog", ("go", 1, false)),
            new JobSpec { Id = "type", Judgment = "type in it", After = new() { "open" },
                Options = new() { new JobOption { Name = "go", Do = new ClickGesture { X = 2, Y = 10 } } } },
            new JobSpec { Id = "l1", Judgment = "lane job 1", Lane = "revit", Options = new() { new JobOption { Name = "go", Do = new ClickGesture { X = 3, Y = 10 } } } },
            new JobSpec { Id = "l2", Judgment = "lane job 2", Lane = "revit", Options = new() { new JobOption { Name = "go", Do = new ClickGesture { X = 4, Y = 10 } } } },
        });
        foreach (var id in new[] { "open", "type", "l1", "l2" }) Assert.Equal(JobState.Done, (await rig.Until(id)).State);
        var events = rig.Backend.Events.ToList();
        Assert.True(events.FindIndex(e => e.EndsWith("move 1,10")) < events.FindIndex(e => e.EndsWith("move 2,10")));
        Assert.True(events.FindIndex(e => e.EndsWith("move 3,10")) < events.FindIndex(e => e.EndsWith("move 4,10")));
    }

    [Fact]
    public async Task Unsure_or_risky_decisions_go_back_to_the_brain_and_none_skips()
    {
        using var rig = new Rig(new ScriptedDecider(r =>
            r.State.Contains("unsure") ? ("set", 0.4) : r.State.Contains("delete") ? ("delete", 0.8) : ("none", 0.9)));
        rig.Board.Post(new[]
        {
            Job("u", "unsure what to do", ("set", 1, false)),
            Job("d", "delete the duplicate", ("delete", 2, true)),
            Job("n", "this one is fine as it is", ("set", 3, false)),
        });
        Assert.Equal(JobState.NeedsBrain, (await rig.Until("u")).State);
        var d = await rig.Until("d");
        Assert.Equal(JobState.NeedsBrain, d.State);
        Assert.Contains("destructive", d.Detail);
        Assert.Equal(JobState.Skipped, (await rig.Until("n")).State);
        Assert.Empty(rig.Backend.Events);
    }

    [Fact]
    public async Task Expectations_are_checked_and_dependants_of_a_failure_do_not_run()
    {
        using var rig = new Rig(Picks("go", 0.99));
        var job = Job("x", "click OK", ("go", 5, false));
        job.Expect = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "never" };
        job.ExpectTimeoutMs = 100;
        rig.Board.Post(new[] { job, new JobSpec { Id = "y", Judgment = "next", After = new() { "x" }, Options = new() { new JobOption { Name = "go", Do = new ClickGesture { X = 6, Y = 10 } } } } });
        var x = await rig.Until("x");
        Assert.Equal(JobState.Failed, x.State);
        Assert.Contains("did not happen", x.Detail);
        var y = await rig.Until("y");
        Assert.Equal(JobState.Cancelled, y.State);
        Assert.DoesNotContain(rig.Backend.Events, e => e.EndsWith("move 6,10"));
    }

    [Fact]
    public async Task Without_a_model_only_single_safe_options_run()
    {
        using var rig = new Rig(new DirectOnlyDecider());
        rig.Board.Post(new[]
        {
            Job("one", "do the one thing", ("go", 1, false)),
            Job("two", "pick one", ("a", 2, false), ("b", 3, false)),
        });
        Assert.Equal(JobState.Done, (await rig.Until("one")).State);
        Assert.Equal(JobState.NeedsBrain, (await rig.Until("two")).State);
    }

    [Fact]
    public void Bad_jobs_are_refused_whole()
    {
        using var rig = new Rig(Picks("go", 1));
        var ex = Assert.Throws<GestureException>(() => rig.Board.Post(new[]
        {
            Job("ok", "fine", ("go", 1, false)),
            new JobSpec { Id = "bad", Judgment = "", Options = new() { new JobOption { Name = "none" } } },
            new JobSpec { Id = "dep", Judgment = "x", After = new() { "ghost" }, Options = new() { new JobOption { Name = "go", Do = new ClickGesture() } } },
            new JobSpec { Id = "dir", Judgment = "x", Direct = true, Options = new() { new JobOption { Name = "del", Destructive = true, Do = new ClickGesture() } } },
        }));
        Assert.Contains("judgment is required", ex.Message);
        Assert.Contains("ghost", ex.Message);
        Assert.Contains("cannot be destructive", ex.Message);
        Assert.Empty(rig.Board.List());
    }
}

public class LiveFolderTests
{
    [Fact]
    public async Task Jobs_dropped_in_the_inbox_run_and_results_and_events_are_written()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mc-live-" + Guid.NewGuid().ToString("N"));
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var hub = new PerceptionHub();
        using var board = new BoardScheduler(arbiter, hub, new[] { arbiter.Acquire("hand 1").Id }, new DirectOnlyDecider());
        using var folder = new LiveFolder(dir, hub, board, () => "# state");
        try
        {
            File.WriteAllText(Path.Combine(folder.Inbox, "a.json"),
                """{"id": "f1", "judgment": "press OK on the dialog", "options": [{"name": "ok", "do": {"kind": "click", "x": 40, "y": 50}}]}""");
            File.WriteAllText(Path.Combine(folder.Inbox, "b.json"), """{"id": "f2", "judgement": "typo"}""");
            folder.ScanInbox();

            async Task<bool> Eventually(Func<bool> check)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!check() && sw.ElapsedMilliseconds < 5000) await Task.Delay(20);
                return check();
            }
            var result = Path.Combine(dir, "jobs", "results", "f1.json");
            Assert.True(await Eventually(() => File.Exists(result)));
            Assert.Contains("\"state\":\"done\"", File.ReadAllText(result));
            Assert.Contains("1:move 40,50", backend.Events);
            Assert.True(await Eventually(() => File.Exists(Path.Combine(dir, "jobs", "accepted", "a.json"))));
            Assert.True(await Eventually(() => File.Exists(Path.Combine(dir, "jobs", "rejected", "b.json.error.txt"))));
            Assert.Contains("judgement", File.ReadAllText(Path.Combine(dir, "jobs", "rejected", "b.json.error.txt")));
            var events = Path.Combine(dir, "events.jsonl");
            Assert.True(await Eventually(() => File.Exists(events) && File.ReadAllText(events).Contains("f1")));
            Assert.True(await Eventually(() => File.Exists(Path.Combine(dir, "state.md"))));
        }
        finally
        {
            folder.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
