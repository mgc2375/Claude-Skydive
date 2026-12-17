using System.Text.Json.Nodes;
using ClaudeSkydive.Board;
using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Voice.Tests;

public class HandsFreeTests
{
    private sealed class Rig : IDisposable
    {
        public readonly Clock Clock = new();
        public readonly FakeMic Mic = new();
        public readonly FakeCaption Caption = new();
        public readonly FakeEngine Engine = new();
        public readonly List<string> Typed = new();
        public readonly Dictation D;
        public Rig() => D = new Dictation(Engine, Mic, Caption, t => { lock (Typed) Typed.Add(t); return Task.CompletedTask; },
            new VoiceOptions { ApiKey = "k" }, () => Clock.Now);
        public void Tap() { D.KeyDown(); Clock.Advance(80); D.KeyUp(); Clock.Advance(120); }
        public void Dispose() => D.Dispose();
    }

    [Fact]
    public async Task Two_taps_listen_without_holding_and_a_tap_ends_it()
    {
        using var r = new Rig();
        r.Tap();
        r.D.KeyDown(); r.Clock.Advance(80); r.D.KeyUp(); // the second tap: hands-free from here
        Assert.True(r.D.Active);
        Assert.Contains(r.Caption.Shown, s => s.Contains("hands-free"));
        r.Mic.Say(Audio.Tone(2000));
        r.Clock.Advance(2000);
        await Task.Delay(50);
        Assert.Empty(r.Typed);
        r.D.KeyDown(); // the tap that ends it
        r.Clock.Advance(80);
        r.D.KeyUp();
        await r.D.Idle;
        Assert.False(r.D.Active);
        Assert.Equal(new[] { "heard 2000 ms " }, r.Typed);
    }

    [Fact]
    public async Task Taps_far_apart_are_just_taps()
    {
        using var r = new Rig();
        r.Tap();
        r.Clock.Advance(1000);
        r.Tap();
        await r.D.Idle;
        Assert.False(r.D.Active);
        Assert.Empty(r.Typed);
    }
}

public class TellUserTests
{
    [Fact]
    public async Task Claude_can_tell_the_person_something_in_the_caption()
    {
        var caption = new FakeCaption();
        var teller = new CaptionTeller(caption);
        var live = Rig.Live(teller.Tell);
        var r = await LiveApi.Handle(live, Rig.Arbiter, LiveMethods.Tell, new JsonObject { ["text"] = "Done: 14 doors tagged.", ["seconds"] = 2, ["brain"] = "lead" }, new LookState(), default);
        Assert.Contains(caption.Shown, s => s == "Claude: Done: 14 doors tagged.");
        Assert.Contains(live.Eyes.EventsAfter(0), e => e.Kind == PerceptionEvent.Note && e.Text == "lead told the user: Done: 14 doors tagged.");
        await Task.Delay(2300);
        Assert.Equal(1, caption.Hides);
    }

    [Fact]
    public void Never_over_your_own_dictation()
    {
        var caption = new FakeCaption();
        new CaptionTeller(caption, () => true).Tell("hello", 3);
        Assert.Empty(caption.Shown);
    }

    [Fact]
    public async Task Without_a_caption_it_says_so()
    {
        var live = Rig.Live(null);
        var ex = await Assert.ThrowsAsync<GestureException>(() => LiveApi.Handle(live, Rig.Arbiter, LiveMethods.Tell, new JsonObject { ["text"] = "hi" }, new LookState(), default));
        Assert.Contains("no caption", ex.Message);
    }

    private static class Rig
    {
        public static readonly Arbiter Arbiter = new(new ClaudeSkydive.Tests.FakeBackend());
        public static LiveServices Live(Action<string, int>? tell)
        {
            var eyes = new PerceptionHub();
            return new LiveServices
            {
                Eyes = eyes,
                Board = new BoardScheduler(Arbiter, eyes, new[] { Arbiter.Acquire("hand").Id }, new ClaudeSkydive.Board.DirectOnlyDecider()),
                Render = (_, _, _) => new ClipImage(Array.Empty<byte>(), "image/jpeg"),
                Monitors = () => new List<RectPx> { new(0, 0, 1920, 1080) },
                Tell = tell,
            };
        }
    }
}

[Collection("settings folder")]
public class VoiceCheckTests
{
    private sealed class TalkingMic : IMicrophone
    {
        public bool Running { get; private set; }
        public void Start(Action<short[]> onAudio) { Running = true; onAudio(Audio.Tone(1000)); }
        public void Stop() => Running = false;
        public void Dispose() { }
    }

    [Fact]
    public async Task It_says_which_way_works_and_what_was_heard()
    {
        await using var riva = await FakeRiva.StartAsync();
        var dir = Path.Combine(Path.GetTempPath(), "skydive-voicecheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "nvidia.json"), """{"api_key":"k"}""");
        File.WriteAllText(Path.Combine(dir, "voice.json"), $$"""{"grpc_url":"{{riva.Url}}","http_url":"{{riva.UploadUrl}}"}""");
        var before = Environment.GetEnvironmentVariable("CLAUDE_SKYDIVE_DIR");
        var key = Environment.GetEnvironmentVariable("NVIDIA_API_KEY");
        Environment.SetEnvironmentVariable("CLAUDE_SKYDIVE_DIR", dir);
        Environment.SetEnvironmentVariable("NVIDIA_API_KEY", null);
        try
        {
            var lines = new List<string>();
            var code = await VoiceCheck.RunAsync(new TalkingMic(), lines.Add, seconds: 1);
            Assert.Equal(0, code);
            Assert.Contains(lines, l => l.StartsWith("PASS microphone: 1.0 s"));
            Assert.Contains(lines, l => l.StartsWith("PASS live") && l.Contains("word10."));
            Assert.Contains(lines, l => l.StartsWith("PASS uploads") && l.Contains("uploaded 1000 ms"));
            Assert.Contains(lines, l => l.Contains("hear you live"));

            riva.Refuse = true;
            lines.Clear();
            Assert.Equal(0, await VoiceCheck.RunAsync(new TalkingMic(), lines.Add, seconds: 1));
            Assert.Contains(lines, l => l.StartsWith("FAIL live"));
            Assert.Contains(lines, l => l.Contains("will use the uploads"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_SKYDIVE_DIR", before);
            Environment.SetEnvironmentVariable("NVIDIA_API_KEY", key);
            Directory.Delete(dir, true);
        }
    }
}
