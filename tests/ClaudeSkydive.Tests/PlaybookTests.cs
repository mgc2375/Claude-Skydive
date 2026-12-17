using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

public class PlaybookTests
{
    private static readonly ArbiterOptions Fast = new() { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0, DragStepMs = 0 };

    [Fact]
    public void Broken_playbooks_are_refused_before_anything_runs()
    {
        var p = new Playbook
        {
            Steps =
            {
                new PlayStep { Id = "a", Do = new ClickGesture { X = 1, Y = 1 }, Go = "b" },
                new PlayStep { Id = "a", Wait = new() },
                new PlayStep { When = new() { new PlayBranch { If = new ChangedCondition(), Go = "nowhere" } } },
                new PlayStep { End = "maybe" },
            },
        };
        var problems = PlaybookCheck.Problems(p).ToList();
        Assert.Contains(problems, x => x.Contains("exactly one of"));
        Assert.Contains(problems, x => x.Contains("used twice"));
        Assert.Contains(problems, x => x.Contains("no step 'nowhere'"));
        Assert.Contains(problems, x => x.Contains("end is done, fail or ask"));
    }

    [Fact]
    public async Task Branches_follow_what_the_screen_does_and_unexpected_screens_go_back_to_the_brain()
    {
        var b = new FakeBackend();
        using var arbiter = new Arbiter(b, Fast);
        var hub = new PerceptionHub();
        var hand = arbiter.Acquire("hand").Id;
        var runner = new PlaybookRunner(arbiter, hub, new DirectOnlyDecider(), new DecisionPolicy(), () => null);
        Playbook Make() => new()
        {
            Steps =
            {
                new PlayStep { Do = new ClickGesture { X = 10, Y = 10 } },
                new PlayStep { When = new()
                {
                    new PlayBranch { If = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Warning" }, Go = "warn" },
                    new PlayBranch { If = new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Saved" }, Go = "done" },
                }, TimeoutMs = 300, Else = "ask" },
                new PlayStep { Id = "warn", Do = new KeysGesture { Combo = "enter" } },
                new PlayStep { End = "done", Say = "dismissed the warning" },
                new PlayStep { Id = "ask", End = "ask", Say = "neither a warning nor a save" },
            },
        };

        var run = runner.RunAsync(hand, Make(), "save", CancellationToken.None);
        // The warning appears once the click has happened (a fixed delay races a slow machine).
        for (var i = 0; i < 400 && !b.Events.Any(e => e.Contains("up Left")); i++) await Task.Delay(5);
        hub.Add(UiKinds.WindowOpened, "warning", ui: new UiInfo("Warning", "Window", null, "Warning", null, null));
        var r = await run;
        Assert.Equal(JobState.Done, r.State);
        Assert.Contains("dismissed the warning", r.Detail);
        Assert.Contains("key down 0D", b.Events);

        var silent = await runner.RunAsync(hand, Make(), "save", CancellationToken.None);
        Assert.Equal(JobState.NeedsBrain, silent.State);
        Assert.Contains("neither a warning nor a save", silent.Detail);
    }

    [Fact]
    public async Task Choose_asks_the_decision_model_which_way_to_go()
    {
        var b = new FakeBackend();
        using var arbiter = new Arbiter(b, Fast);
        var hub = new PerceptionHub();
        var hand = arbiter.Acquire("hand").Id;
        var model = new ScriptedDecider(r => r.Options.Any(o => o.Name == "overwrite") ? ("keep_both", 0.93) : ("none", 0.9));
        var runner = new PlaybookRunner(arbiter, hub, model, new DecisionPolicy(), () => "dialog: file already exists");
        var r = await runner.RunAsync(hand, new Playbook
        {
            Steps =
            {
                new PlayStep { Choose = new()
                {
                    new PlayChoice { Name = "overwrite", Description = "replace the existing file", Go = "o" },
                    new PlayChoice { Name = "keep_both", Description = "save as a new copy", Go = "k" },
                } },
                new PlayStep { Id = "o", Do = new ClickGesture { X = 1, Y = 1 }, },
                new PlayStep { End = "done" },
                new PlayStep { Id = "k", Do = new ClickGesture { X = 2, Y = 2 } },
            },
        }, "a file with this name exists; do not lose the old one", CancellationToken.None);
        Assert.Equal(JobState.Done, r.State);
        Assert.Contains("1:move 2,2", b.Events);
        Assert.DoesNotContain("1:move 1,1", b.Events);
        Assert.Contains(r.Trace, t => t.Contains("keep_both"));
    }

    [Fact]
    public async Task A_playbook_that_loops_or_overruns_is_stopped()
    {
        using var arbiter = new Arbiter(new FakeBackend(), Fast);
        var hub = new PerceptionHub();
        var hand = arbiter.Acquire("hand").Id;
        var runner = new PlaybookRunner(arbiter, hub, new DirectOnlyDecider(), new DecisionPolicy(), () => null);
        var loop = await runner.RunAsync(hand, new Playbook { Steps = { new PlayStep { Id = "x", Go = "x" } } }, "loop", CancellationToken.None);
        Assert.Equal(JobState.Failed, loop.State);
        Assert.Contains("loop", loop.Detail);

        var slow = await runner.RunAsync(hand, new Playbook
        {
            TimeoutMs = 150,
            Steps = { new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.MenuOpened } }, TimeoutMs = 5000 } },
        }, "slow", CancellationToken.None);
        Assert.Equal(JobState.Failed, slow.State);
        Assert.Contains("did not finish within 150 ms", slow.Detail);
    }
}
