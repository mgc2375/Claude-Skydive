using ModelContextProtocol.Protocol;
using ClaudeSkydive.Access;
using ClaudeSkydive.Board;
using ClaudeSkydive.Mcp;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

public class TeamTests
{
    private static readonly ArbiterOptions Fast = new() { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0, DragStepMs = 0 };

    private static Area Place(string name, int x, int y, int w, int h) => new() { Name = name, Region = new[] { x, y, w, h } };

    [Fact]
    public void A_lead_plans_areas_and_helpers_take_them_one_each()
    {
        var team = new TeamBoard();
        var plan = team.Plan("lead", new[] { Place("Level 1", 0, 0, 960, 540), Place("Level 2", 960, 0, 960, 540), new Area { Name = "Schedules", Items = new() { "doors", "windows" } } });
        Assert.Equal(new[] { "a1", "a2", "a3" }, plan.Select(a => a.Id));

        Assert.Equal("Level 1", team.Claim("h1", null)!.Name);
        Assert.Equal("Level 2", team.Claim("h2", null)!.Name);
        Assert.Equal("Level 1", team.Claim("h1", null)!.Name); // asking again gives back your own, not a second one
        var taken = Assert.Throws<GestureException>(() => team.Claim("h3", "a1"));
        Assert.Contains("h1's", taken.Message);
        Assert.Equal("Schedules", team.Claim("h3", null)!.Name);
        Assert.Null(team.Claim("h4", null));

        Assert.Throws<GestureException>(() => team.Release("h2", "a1", AreaState.Done, null));
        team.Release("h1", "a1", AreaState.Done, "all doors checked");
        var status = team.Status("h1");
        Assert.Contains("1 done, 2 in progress", status);
        Assert.Contains("all doors checked", status);
    }

    [Fact]
    public void A_job_that_touches_another_brains_area_is_refused_and_one_in_your_own_joins_its_lane()
    {
        var team = new TeamBoard();
        team.Plan("lead", new[] { Place("Left", 0, 0, 960, 1080), Place("Right", 960, 0, 960, 1080), new Area { Name = "Props", Window = "Properties" } });
        team.Claim("h1", "Left");
        team.Claim("h2", "Right");
        team.Claim("h3", "Props");

        var intoRight = new JobSpec { Judgment = "x", Options = { new JobOption { Name = "go", Do = new ClickGesture { X = 1500, Y = 300 } } } };
        Assert.Contains("which h2 is working on", team.Admit(intoRight, "h1"));

        var mine = new JobSpec { Judgment = "x", Options = { new JobOption { Name = "go", Do = new ClickGesture { X = 100, Y = 300 } } } };
        Assert.Null(team.Admit(mine, "h1"));
        Assert.Equal("area:a1", mine.Lane);

        var props = new JobSpec { Judgment = "x", Options = { new JobOption { Name = "set", Do = new UiGesture
            { Element = new UiQuery { Name = "Width", Window = "Properties" }, Action = UiAction.SetValue, Value = "9" } } } };
        Assert.Contains("h3", team.Admit(props, "h1"));
        // A brain whose area ends is out of everyone's way again.
        team.Release("h3", "Props", AreaState.Done, null);
        Assert.Null(team.Admit(props, "h1"));
    }

    [Fact]
    public void A_brain_that_goes_quiet_loses_its_area()
    {
        var now = DateTime.UtcNow;
        var team = new TeamBoard { Clock = () => now, StaleAfter = TimeSpan.FromMinutes(3) };
        team.Plan("lead", new[] { new Area { Name = "A" } });
        team.Claim("h1", null);
        now += TimeSpan.FromMinutes(2);
        Assert.Null(team.Claim("h2", null));
        now += TimeSpan.FromMinutes(2);
        Assert.Equal("A", team.Claim("h2", null)!.Name);
        Assert.Contains(team.NotesFor("h2", 0), n => n.Text.Contains("h1 went quiet"));
    }

    [Fact]
    public void Notes_reach_everyone_the_named_brain_or_the_areas_owner_and_never_their_writer()
    {
        var team = new TeamBoard();
        team.Plan("lead", new[] { new Area { Id = "L2", Name = "Level 2" } });
        team.Claim("h2", "L2");
        team.Note("h1", null, null, "grids are locked");
        team.Note("h1", "h3", null, "for h3 only");
        team.Note("h1", "L2", null, "clash at C4 is in your area");
        Assert.Equal(new[] { "grids are locked", "clash at C4 is in your area" }, team.NotesFor("h2", 0).Where(n => n.From == "h1").Select(n => n.Text));
        Assert.Equal(new[] { "grids are locked", "for h3 only" }, team.NotesFor("h3", 0).Where(n => n.From == "h1").Select(n => n.Text));
        Assert.DoesNotContain(team.NotesFor("h1", 0), n => n.From == "h1");
    }

    private sealed class Rig : IDisposable
    {
        public FakeBackend Backend { get; } = new() { MaxCursors = 6 };
        public Arbiter Arbiter { get; }
        public PerceptionHub Eyes { get; } = new();
        public BoardScheduler Board { get; }
        public Rig(int hands)
        {
            Arbiter = new Arbiter(Backend, Fast);
            var ids = Enumerable.Range(1, hands).Select(i => Arbiter.Acquire($"hand {i}").Id).ToList();
            Board = new BoardScheduler(Arbiter, Eyes, ids, new DirectOnlyDecider());
        }
        public async Task All(int timeoutMs = 8000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && Board.List().Any(j => !j.Final)) await Task.Delay(10);
            Assert.All(Board.List(), j => Assert.Equal(JobState.Done, j.State));
        }
        public void Dispose() { Board.Dispose(); Arbiter.Dispose(); }
    }

    private static JobSpec Slow(string id, string brain, int x, int priority = 0) => new()
    {
        Id = id, Judgment = id, Brain = brain, Direct = true, Priority = priority,
        Options = { new JobOption { Name = "go", Do = new SequenceGesture { Steps = { new ClickGesture { X = x, Y = 10 }, new WaitGesture { Ms = 40 } } } } },
    };

    [Fact]
    public async Task One_busy_brain_cannot_take_every_hand_turns_alternate()
    {
        using var rig = new Rig(hands: 1);
        rig.Board.Post(Enumerable.Range(1, 4).Select(i => Slow($"a{i}", "alpha", i)).ToList());
        rig.Board.Post(new[] { Slow("b1", "beta", 100), Slow("b2", "beta", 101) });
        await rig.All();
        var order = rig.Board.List().OrderBy(j => j.EndedAt).Select(j => j.Id).ToList();
        // beta's jobs are not left until all of alpha's are done.
        Assert.True(order.IndexOf("b1") <= 2, string.Join(" ", order));
        Assert.True(order.IndexOf("b2") <= 4, string.Join(" ", order));
    }

    [Fact]
    public async Task Urgent_jobs_jump_the_queue()
    {
        using var rig = new Rig(hands: 1);
        rig.Board.Post(Enumerable.Range(1, 4).Select(i => Slow($"n{i}", "alpha", i)).ToList());
        rig.Board.Post(new[] { Slow("urgent", "alpha", 50, priority: 10) });
        await rig.All();
        var order = rig.Board.List().OrderBy(j => j.EndedAt).Select(j => j.Id).ToList();
        Assert.True(order.IndexOf("urgent") <= 1, string.Join(" ", order));
    }

    [Fact]
    public void The_board_refuses_a_job_in_someone_elses_area_and_says_why()
    {
        using var rig = new Rig(hands: 2);
        rig.Board.Team = new TeamBoard();
        rig.Board.Team.Plan("lead", new[] { Place("Right", 960, 0, 960, 1080) });
        rig.Board.Team.Claim("h2", null);
        var ex = Assert.Throws<GestureException>(() => rig.Board.Post(new[] { Slow("x", "h1", 1500) }));
        Assert.Contains("which h2 is working on", ex.Message);
        Assert.Contains("team_note", ex.Message);
        rig.Board.Post(new[] { Slow("y", "h2", 1500) });
    }
}

/// <summary>A lead and helper agents through the real tools and server, sharing one connection.</summary>
[Collection("daemon")]
public sealed class TeamEndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mc-team-" + Guid.NewGuid().ToString("N"));
    private readonly FakeBackend _backend = new() { MaxCursors = 5 };
    private readonly Arbiter _arbiter;
    private readonly PerceptionHub _eyes = new();
    private readonly BoardScheduler _board;
    private readonly DaemonServer _server;
    private readonly List<ClipPlan> _rendered = new();

    public TeamEndToEndTests()
    {
        Environment.SetEnvironmentVariable("CLAUDE_SKYDIVE_DIR", _dir);
        _arbiter = new Arbiter(_backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var hands = new[] { _arbiter.Acquire("hand 1").Id, _arbiter.Acquire("hand 2").Id };
        _board = new BoardScheduler(_arbiter, _eyes, hands, new ScriptedDecider(r => (r.Options[0].Name, 0.97)));
        var team = new TeamBoard();
        _board.Team = team;
        _server = new DaemonServer(_arbiter, req => new Shot(new byte[] { 1 }, "image/jpeg", ScreenMapping.Fit(req.Region, req.MaxWidth, req.MaxHeight)),
            () => new List<RectPx> { Frames.Screen })
        {
            Live = new LiveServices
            {
                Eyes = _eyes, Board = _board, Team = team, Monitors = () => new List<RectPx> { Frames.Screen },
                Render = (plan, _, _) => { lock (_rendered) _rendered.Add(plan); return new ClipImage(new byte[] { 0xFF, 0xD8 }, "image/jpeg"); },
            },
        };
        _server.Start();
        _eyes.AddFrame(Frames.Make(1, DateTime.UtcNow));
    }

    private static string TextOf(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [Fact]
    public async Task A_lead_splits_the_work_and_helpers_on_one_connection_each_see_only_their_area_and_their_notes()
    {
        var session = new CursorSession(new DaemonClient("lead", null));
        var first = await BrainTools.Look(session);
        Assert.NotEqual(true, first.IsError);
        var m = session.Mapping!;
        var half = m.ImageWidth / 2.0;

        var plan = await TeamTools.Plan(session, new[]
        {
            new TeamTools.AreaInput { Id = "left", Name = "Left half", X = 0, Y = 0, Width = half, Height = m.ImageHeight, Description = "check doors" },
            new TeamTools.AreaInput { Id = "right", Name = "Right half", X = half, Y = 0, Width = half, Height = m.ImageHeight },
        }, helpers: 2);
        var planText = TextOf(plan);
        Assert.Contains("brief for helper1", planText);
        Assert.Contains("brain: \"helper2\"", planText);

        Assert.Contains("Left half", TextOf(await TeamTools.Claim(session, brain: "helper1")));
        Assert.Contains("Right half", TextOf(await TeamTools.Claim(session, brain: "helper2")));

        // Each helper looks at its own area: its own picture and its own coordinates.
        var l1 = await BrainTools.Look(session, area: "left", brain: "helper1");
        Assert.Contains("your area Left half", TextOf(l1));
        var h1 = session.ForBrain("helper1");
        var h2 = session.ForBrain("helper2");
        await BrainTools.Look(session, area: "right", brain: "helper2");
        Assert.NotSame(h1, h2);
        Assert.NotEqual(h1.Mapping!.OriginX, h2.Mapping!.OriginX);
        Assert.InRange(h2.Mapping.OriginX, Frames.Screen.Width / 2 - 2, Frames.Screen.Width / 2 + 2);

        // helper1 clicking at the right edge of its own picture is still in its own area; it cannot reach into helper2's.
        var ok = await BrainTools.PostJobs(session, new[] { Job("j1", 10, 10) }, brain: "helper1");
        Assert.NotEqual(true, ok.IsError);
        await TeamTools.Note(session, "door D-7 on your side is the wrong type", to: "right", brain: "helper1");
        // The lead's look is the whole screen: (10, 10) there is inside helper1's area, so it is refused.
        var wrong = await BrainTools.PostJobs(session, new[] { Job("j2", 10, 10) });
        Assert.True(wrong.IsError);
        Assert.Contains("helper1 is working on", TextOf(wrong));

        var look2 = await BrainTools.Look(session, area: "right", brain: "helper2");
        Assert.Contains("door D-7 on your side", TextOf(look2));
        var look1 = await BrainTools.Look(session, area: "left", brain: "helper1");
        Assert.DoesNotContain("door D-7", TextOf(look1));

        Assert.Contains("done", TextOf(await TeamTools.Done(session, "left", note: "all doors fine", brain: "helper1")));
        var status = TextOf(await TeamTools.Status(session));
        Assert.Contains("1 done, 1 in progress", status);
    }

    private static BrainTools.JobInput Job(string id, double x, double y) => new()
    {
        Id = id, Judgment = "click it", Direct = true,
        Options = new[] { new BrainTools.OptionInput { Name = "go", Steps = new[] { new CursorTools.SequenceStep { Action = "click", X = x, Y = y } } } },
    };

    public void Dispose()
    {
        _server.Dispose();
        _board.Dispose();
        _arbiter.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
