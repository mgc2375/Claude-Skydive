using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Tests;

public class RecoveryTests
{
    private static readonly ArbiterOptions Fast = new() { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0 };

    private sealed class Rig : IDisposable
    {
        public FakeBackend Backend { get; } = new();
        public Arbiter Arbiter { get; }
        public PerceptionHub Eyes { get; } = new();
        public FakeOcr Ocr { get; } = new();
        public int Hand { get; }
        public Rig()
        {
            Arbiter = new Arbiter(Backend, Fast);
            Hand = Arbiter.Acquire("hand").Id;
            Eyes.AddFrame(Frames.Make(1, DateTime.UtcNow));
            Eyes.Finder = new Finder(new FakeScreen(3840, 2160), Ocr, Eyes, () => new RectPx(0, 0, 3840, 2160));
            Arbiter.Finder = Eyes.Finder;
        }
        public PlaybookRunner Runner(Func<DecisionRequest, (string, double)> pick) =>
            new(Arbiter, Eyes, new ScriptedDecider(pick), new DecisionPolicy(), () => null);
        public void Dialog(string title, RectPx box, params (string Text, RectPx Box)[] lines)
        {
            Ocr.Lines = lines.Select(l => new TextHit(l.Text, l.Box)).ToList();
            Eyes.Add(UiKinds.WindowOpened, $"window opened: {title}", new[] { box }, new UiInfo(title, "Window", null, title, box, null));
        }
        /// <summary>Wait until the hand has pressed ctrl+s (a fixed delay races a slow machine).</summary>
        public async Task Saved()
        {
            for (var i = 0; i < 400 && !Backend.Events.Contains("key up 53"); i++) await Task.Delay(5);
        }
        public void Dispose() => Arbiter.Dispose();
    }

    private static Playbook SaveThenWait(int timeoutMs = 300, bool watch = false) => new()
    {
        WatchDialogs = watch,
        Steps =
        {
            new PlayStep { Do = new KeysGesture { Combo = "ctrl+s" } },
            new PlayStep { Wait = new() { new UiCondition { Kind = UiKinds.WindowOpened, NameContains = "Saved" } }, TimeoutMs = timeoutMs },
        },
    };

    [Fact]
    public async Task An_unexpected_warning_is_accepted_with_its_own_OK_button_and_the_job_carries_on()
    {
        using var rig = new Rig();
        var seen = new List<string>();
        var runner = rig.Runner(r => { seen.Add(r.State); return r.Options.Any(o => o.Name == "accept") ? ("accept", 0.92) : ("none", 0.9); });
        var run = runner.RunAsync(rig.Hand, SaveThenWait(), "save the model", CancellationToken.None);
        await rig.Saved();
        rig.Dialog("Warning", new RectPx(900, 500, 600, 300),
            ("Elements were joined but are not touching.", new RectPx(920, 550, 500, 20)), ("OK", new RectPx(1300, 700, 60, 24)));
        // After the warning is accepted, the save finishes.
        _ = Task.Delay(500).ContinueWith(_ => rig.Eyes.Add(UiKinds.WindowOpened, "saved", ui: new UiInfo("Saved", "Window", null, "Saved", null, null)));
        var r = await run;
        Assert.Equal(JobState.Done, r.State);
        Assert.Contains(r.Trace, t => t.Contains("accepted 'Warning'"));
        Assert.Contains("1:move 1330,712", rig.Backend.Events); // clicked the OK it read, not a guessed key
        Assert.Contains(seen, s => s.Contains("Elements were joined") && s.Contains("buttons: OK"));
    }

    [Fact]
    public async Task A_message_about_replacing_or_deleting_needs_a_much_surer_decision()
    {
        using var rig = new Rig();
        var runner = rig.Runner(r => r.Options.Any(o => o.Name == "accept") ? ("accept", 0.8) : ("none", 0.9));
        var run = runner.RunAsync(rig.Hand, SaveThenWait(), "save the model", CancellationToken.None);
        await rig.Saved();
        rig.Dialog("Confirm", new RectPx(900, 500, 600, 300),
            ("The file already exists. Replace it?", new RectPx(920, 550, 500, 20)), ("Yes", new RectPx(1200, 700, 60, 24)), ("No", new RectPx(1300, 700, 60, 24)));
        var r = await run;
        Assert.Equal(JobState.NeedsBrain, r.State);
        Assert.Contains("deleting or replacing", r.Detail);
        Assert.DoesNotContain(rig.Backend.Events, e => e.Contains("move 1230"));
    }

    [Fact]
    public async Task When_nothing_happens_the_last_action_is_retried()
    {
        using var rig = new Rig();
        var attempts = 0;
        var runner = rig.Runner(r => ("retry", 0.9));
        rig.Backend.Events.Clear();
        var keyWatcher = Task.Run(async () =>
        {
            // The app only reacts to the second ctrl+s (the first one was lost).
            while (rig.Backend.Events.Count(e => e == "key down 53") < 2) await Task.Delay(10);
            rig.Eyes.Add(UiKinds.WindowOpened, "saved", ui: new UiInfo("Saved", "Window", null, "Saved", null, null));
        });
        var r = await runner.RunAsync(rig.Hand, SaveThenWait(), "save the model", CancellationToken.None);
        attempts = rig.Backend.Events.Count(e => e == "key down 53");
        Assert.Equal(JobState.Done, r.State);
        Assert.Equal(2, attempts);
        Assert.Contains(r.Trace, t => t.Contains("retrying"));
    }

    [Fact]
    public async Task A_lone_hand_can_react_to_a_dialog_at_once_instead_of_at_the_timeout()
    {
        using var rig = new Rig();
        var runner = rig.Runner(r => r.Options.Any(o => o.Name == "dismiss") ? ("dismiss", 0.95) : ("none", 0.9));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var run = runner.RunAsync(rig.Hand, SaveThenWait(timeoutMs: 5000, watch: true), "save the model", CancellationToken.None);
        await rig.Saved();
        rig.Dialog("Sign in", new RectPx(900, 500, 600, 300), ("Sign in to continue", new RectPx(920, 550, 300, 20)));
        _ = Task.Delay(300).ContinueWith(_ => rig.Eyes.Add(UiKinds.WindowOpened, "saved", ui: new UiInfo("Saved", "Window", null, "Saved", null, null)));
        var r = await run;
        Assert.Equal(JobState.Done, r.State);
        Assert.Contains(r.Trace, t => t.Contains("dismissed 'Sign in'"));
        Assert.Contains("key down 1B", rig.Backend.Events); // no Cancel button was read: Escape
        Assert.True(sw.ElapsedMilliseconds < 2500, $"took {sw.ElapsedMilliseconds} ms");
    }
}
