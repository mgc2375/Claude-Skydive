using ModelContextProtocol.Protocol;
using ClaudeSkydive.Board;
using ClaudeSkydive.Mcp;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

/// <summary>A brain's look / post_jobs tools against the real server, board and eyes (fake screen, fake hands, scripted model).</summary>
[Collection("daemon")]
public sealed class BrainEndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mc-brain-" + Guid.NewGuid().ToString("N"));
    private readonly FakeBackend _backend = new() { MaxCursors = 5 };
    private readonly Arbiter _arbiter;
    private readonly PerceptionHub _eyes = new();
    private readonly BoardScheduler _board;
    private readonly DaemonServer _server;

    public BrainEndToEndTests()
    {
        Environment.SetEnvironmentVariable("CLAUDE_SKYDIVE_DIR", _dir);
        _arbiter = new Arbiter(_backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var hands = new[] { _arbiter.Acquire("hand 1").Id, _arbiter.Acquire("hand 2").Id };
        _board = new BoardScheduler(_arbiter, _eyes, hands, new ScriptedDecider(r => r.State.Contains("fine") ? ("none", 0.9) : (r.Options[0].Name, 0.97)));
        _server = new DaemonServer(_arbiter, req => new Shot(new byte[] { 1 }, "image/jpeg", ScreenMapping.Fit(req.Region, req.MaxWidth, req.MaxHeight)),
            () => new List<RectPx> { Frames.Screen })
        {
            Live = new LiveServices
            {
                Eyes = _eyes, Board = _board, Monitors = () => new List<RectPx> { Frames.Screen },
                Render = (plan, _, _) => new ClipImage(new byte[] { 0xFF, 0xD8 }, "image/jpeg"),
            },
        };
        _server.Start();
        _eyes.AddFrame(Frames.Make(1, DateTime.UtcNow));
    }

    private static string TextOf(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [Fact]
    public async Task A_brain_looks_posts_jobs_and_sees_the_results_without_holding_a_cursor()
    {
        var brain = new CursorSession(new DaemonClient("brain", null));
        var first = await CursorTools.Screenshot(brain); // any look sets the coordinate space
        var look = await BrainTools.Look(brain);
        Assert.NotEqual(true, look.IsError);
        Assert.Contains("whole screen", TextOf(look));

        var post = await BrainTools.PostJobs(brain, new[]
        {
            new BrainTools.JobInput
            {
                Id = "fix", Judgment = "door D-14 needs FD30S: set the fire rating",
                Options = new[] { new BrainTools.OptionInput { Name = "set_rating", Steps = new[] {
                    new CursorTools.SequenceStep { Action = "click", X = 100, Y = 50 },
                    new CursorTools.SequenceStep { Action = "type", Text = "FD30S" } } } },
            },
            new BrainTools.JobInput
            {
                Id = "leave", Judgment = "the plant room door is fine as it is",
                Options = new[] { new BrainTools.OptionInput { Name = "touch", Steps = new[] { new CursorTools.SequenceStep { Action = "click", X = 5, Y = 5 } } } },
            },
        });
        Assert.NotEqual(true, post.IsError);

        CallToolResult? after = null;
        for (var i = 0; i < 50 && !(after is not null && TextOf(after).Contains("fix [Done]") && TextOf(after).Contains("leave [Skipped]")); i++)
        {
            await Task.Delay(50);
            after = await BrainTools.Look(brain, until: new[] { new BrainTools.ConditionInput { Type = "stable", Ms = 10 } }, timeout_ms: 200);
        }
        var text = TextOf(after!);
        Assert.Contains("fix [Done] chose 'set_rating'", text);
        Assert.Contains("leave [Skipped]", text);
        // Image (100, 50) at scale 3 is screen (301, 151); typed on a hand, not the brain.
        Assert.Contains(_backend.Events, e => e.EndsWith("move 301,151"));
        Assert.Contains("text FD30S", _backend.Events);
        Assert.Equal(2, _arbiter.List().Count); // only the two hands: looking and posting took no cursor
    }

    [Fact]
    public async Task Posting_before_looking_is_refused()
    {
        var brain = new CursorSession(new DaemonClient("brain", null));
        var r = await BrainTools.PostJobs(brain, new[] { new BrainTools.JobInput { Judgment = "x", Options = new[] { new BrainTools.OptionInput { Name = "a", Steps = new[] { new CursorTools.SequenceStep { Action = "click", X = 1, Y = 1 } } } } } });
        Assert.True(r.IsError);
        Assert.Contains("Look first", TextOf(r));
    }

    [Fact]
    public async Task Each_brain_sees_its_own_results_and_a_still_screen_sends_no_image()
    {
        var alpha = new CursorSession(new DaemonClient("alpha", null));
        var beta = new CursorSession(new DaemonClient("beta", null));
        var first = await BrainTools.Look(alpha);
        Assert.Contains(first.Content, c => c is ImageContentBlock); // the first look always has a picture
        await BrainTools.Look(beta);

        BrainTools.JobInput Job(string id) => new()
        {
            Id = id, Judgment = $"do {id}", Direct = true,
            Options = new[] { new BrainTools.OptionInput { Name = "go", Steps = new[] { new CursorTools.SequenceStep { Action = "keys", Combo = "f5" } } } },
        };
        await BrainTools.PostJobs(alpha, new[] { Job("a1") });
        await BrainTools.PostJobs(beta, new[] { Job("b1") });
        await Task.Delay(300);

        var a = TextOf(await BrainTools.Look(alpha, image: "auto"));
        Assert.Contains("a1 [Done]", a);
        Assert.DoesNotContain("b1 [Done]", a);
        Assert.Contains("Other brains' jobs finished since your last look: 1", a);

        // Nothing on screen changed (the fake screen is still): text only, no image tokens spent.
        var still = await BrainTools.Look(alpha);
        Assert.DoesNotContain(still.Content, c => c is ImageContentBlock);
        Assert.Contains("No image", TextOf(still));
    }

    [Fact]
    public async Task A_brain_posts_a_playbook_and_a_pre_posted_job()
    {
        var brain = new CursorSession(new DaemonClient("brain", null));
        await BrainTools.Look(brain);
        var r = await BrainTools.PostJobs(brain, new[]
        {
            new BrainTools.JobInput
            {
                Id = "pb", Judgment = "press F2, wait for the rename box, type the name", Direct = true,
                Options = new[] { new BrainTools.OptionInput { Name = "rename", Playbook = new[]
                {
                    new BrainTools.PlayStepInput { Do = new[] { new CursorTools.SequenceStep { Action = "keys", Combo = "f2" } } },
                    new BrainTools.PlayStepInput { Wait = new[] { new BrainTools.ConditionInput { Type = "ui", Kind = "focus", NameContains = "rename" } }, TimeoutMs = 2000 },
                    new BrainTools.PlayStepInput { Do = new[] { new CursorTools.SequenceStep { Action = "type", Text = "D-14" } } },
                } } },
            },
            new BrainTools.JobInput
            {
                Id = "pre", Judgment = "if a warning appears, accept it", Direct = true, WhenTimeoutMs = 3000,
                When = new BrainTools.ConditionInput { Type = "ui", Kind = "window_opened", NameContains = "Warning" },
                Options = new[] { new BrainTools.OptionInput { Name = "ok", Steps = new[] { new CursorTools.SequenceStep { Action = "keys", Combo = "enter" } } } },
            },
        });
        Assert.NotEqual(true, r.IsError);
        await Task.Delay(100);
        _eyes.Add(UiKinds.Focus, "focus", ui: new UiInfo("rename box", "Edit", null, "Explorer", null, null));
        _eyes.Add(UiKinds.WindowOpened, "warning", ui: new UiInfo("Warning", "Window", null, "Warning", null, null));
        for (var i = 0; i < 60 && _board.List().Any(j => !j.Final); i++) await Task.Delay(25);
        var jobs = _board.List().ToDictionary(j => j.Id);
        Assert.Equal(JobState.Done, jobs["pb"].State);
        Assert.Equal(JobState.Done, jobs["pre"].State);
        Assert.Contains("text D-14", _backend.Events);
        Assert.Contains(jobs["pb"].Trace!, t => t.Contains("saw"));
    }

    public void Dispose()
    {
        _server.Dispose();
        _board.Dispose();
        _arbiter.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
