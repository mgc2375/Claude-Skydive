using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Tests;

public class RoutineTests
{
    private static Playbook Template() => new()
    {
        Steps =
        {
            new PlayStep { Do = new TypeGesture { Text = "{{width}}", FocusX = 10, FocusY = 10 } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.Value, ValueContains = "{{width}}" } }, TimeoutMs = 1000 },
            new PlayStep { Do = new KeysGesture { Combo = "{{confirm}}" } },
        },
    };

    [Fact]
    public void Placeholders_are_filled_safely_and_checked()
    {
        var filled = RoutineStore.Fill(Template(), new Dictionary<string, string> { ["width"] = "9\"26\\", ["confirm"] = "enter" });
        Assert.Equal("9\"26\\", ((TypeGesture)filled.Steps[0].Do!).Text); // quotes and backslashes cannot break the playbook
        Assert.Equal("enter", ((KeysGesture)filled.Steps[2].Do!).Combo);
        Assert.Equal(new[] { "width", "confirm" }, RoutineStore.ParamsOf(Template()));
        Assert.Contains("needs confirm", Assert.Throws<GestureException>(() => RoutineStore.Fill(Template(), new Dictionary<string, string> { ["width"] = "1" })).Message);
        Assert.Contains("has no height", Assert.Throws<GestureException>(() =>
            RoutineStore.Fill(Template(), new Dictionary<string, string> { ["width"] = "1", ["confirm"] = "enter", ["height"] = "2" })).Message);
    }

    [Fact]
    public async Task A_playbook_that_succeeds_is_saved_and_reused_with_new_values_and_decisions_are_logged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mc-routines-" + Guid.NewGuid().ToString("N"));
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var eyes = new PerceptionHub();
        // The pretend app echoes typed text back as a value event, like a real field would.
        backend.OnText = t => eyes.Add(UiKinds.Value, $"value {t}", ui: new UiInfo("Width", "Edit", null, "Type Properties", null, t));
        using var board = new BoardScheduler(arbiter, eyes, new[] { arbiter.Acquire("hand").Id },
            new ScriptedDecider(r => (r.Options[0].Name, 0.95))) { Routines = new RoutineStore(Path.Combine(dir, "routines")) };
        using var folder = new LiveFolder(dir, eyes, board, () => "");
        try
        {
            board.Post(new[]
            {
                new JobSpec { Id = "first", Judgment = "set the width to 926",
                    Options = new() { new JobOption { Name = "set_width", Run = Template(), Args = new() { ["width"] = "926", ["confirm"] = "enter" },
                        SaveAs = new SaveAs { Name = "set width", Description = "type a width into Type Properties and confirm" } } } },
            });
            await Until(board, "first");
            var saved = board.Routines!.Get("set width");
            Assert.NotNull(saved);
            Assert.Equal(new[] { "width", "confirm" }, saved!.Params);
            Assert.Contains("{{width}}", Json.Serialize(saved.Playbook)); // saved with placeholders, not with 926

            board.Post(new[]
            {
                new JobSpec { Id = "again", Judgment = "set the width to 1010",
                    Options = new() { new JobOption { Name = "set_width", Routine = "set width", Args = new() { ["width"] = "1010", ["confirm"] = "tab" } } } },
            });
            Assert.Equal(JobState.Done, (await Until(board, "again")).State);
            Assert.Contains("text 1010", backend.Events);
            Assert.Equal(1, board.Routines.Get("set width")!.Successes);

            // It is on disk for the next run of the daemon.
            Assert.NotNull(new RoutineStore(Path.Combine(dir, "routines")).Get("set width"));

            var log = Path.Combine(dir, "learning", "decisions.jsonl");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !(File.Exists(log) && File.ReadAllLines(log).Length >= 4)) await Task.Delay(20);
            var lines = File.ReadAllLines(log);
            Assert.Contains(lines, l => l.Contains("\"job\":\"first\"") && l.Contains("\"choice\":\"set_width\"") && l.Contains("set the width to 926"));
            Assert.Contains(lines, l => l.Contains("\"job\":\"again\"") && l.Contains("\"outcome\":\"done\""));
        }
        finally
        {
            folder.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void An_unknown_routine_or_missing_values_are_refused_at_posting()
    {
        using var arbiter = new Arbiter(new FakeBackend());
        var eyes = new PerceptionHub();
        using var board = new BoardScheduler(arbiter, eyes, new[] { arbiter.Acquire("hand").Id }, new DirectOnlyDecider()) { Routines = new RoutineStore(null) };
        board.Routines.Save(new SaveAs { Name = "r" }, Template());
        var ex = Assert.Throws<GestureException>(() => board.Post(new[]
        {
            new JobSpec { Id = "a", Judgment = "x", Options = new() { new JobOption { Name = "o", Routine = "ghost" } } },
            new JobSpec { Id = "b", Judgment = "x", Options = new() { new JobOption { Name = "o", Routine = "r", Args = new() { ["width"] = "1" } } } },
        }));
        Assert.Contains("no routine 'ghost'", ex.Message);
        Assert.Contains("needs confirm", ex.Message);
    }

    private static async Task<JobStatus> Until(BoardScheduler board, string id)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            var s = board.List().First(j => j.Id == id);
            if (s.Final) return s;
            await Task.Delay(10);
        }
        throw new TimeoutException(id);
    }
}
