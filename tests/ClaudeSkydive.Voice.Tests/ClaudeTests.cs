using ClaudeSkydive.Host;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Voice.Tests;

public class TalkToClaudeTests
{
    [Theory]
    [InlineData("Claude, select all the doors on level 2.", "Select all the doors on level 2.")]
    [InlineData("Hey Claude open the door schedule", "Open the door schedule")]
    [InlineData("OK, Claude: tag these.", "Tag these.")]
    [InlineData("Clawed, check the sheet numbers", "Check the sheet numbers")]
    [InlineData("Cloud, renumber the rooms", "Renumber the rooms")]
    public void Starting_with_claude_is_an_instruction(string heard, string instruction) => Assert.Equal(instruction, Spoken.ForClaude(heard));

    [Theory]
    [InlineData("Cloud storage is full")]
    [InlineData("Dear Claudette, thanks")]
    [InlineData("I asked Claude yesterday")]
    [InlineData("Claude.")]
    public void Ordinary_dictation_is_not(string heard) => Assert.Null(Spoken.ForClaude(heard));

    [Fact]
    public async Task An_instruction_goes_to_claude_not_the_keyboard()
    {
        var clock = new Clock();
        var mic = new FakeMic();
        var typed = new List<string>();
        var told = new List<string>();
        using var d = new Dictation(new FakeEngine { Heard = _ => "Claude, zoom to the stair core." }, mic, null,
            t => { typed.Add(t); return Task.CompletedTask; }, new VoiceOptions { ApiKey = "k" }, () => clock.Now,
            toClaude: t => { told.Add(t); return Task.CompletedTask; });
        d.KeyDown(); mic.Say(Audio.Tone(900)); clock.Advance(900); await Task.Delay(50); d.KeyUp(); await d.Idle;
        Assert.Equal(new[] { "Zoom to the stair core." }, told);
        Assert.Empty(typed);
    }

    [Fact]
    public async Task With_talking_to_claude_off_it_is_typed()
    {
        var clock = new Clock();
        var mic = new FakeMic();
        var typed = new List<string>();
        using var d = new Dictation(new FakeEngine { Heard = _ => "Claude, hello." }, mic, null,
            t => { typed.Add(t); return Task.CompletedTask; }, new VoiceOptions { ApiKey = "k", TalkToClaude = false }, () => clock.Now,
            toClaude: _ => throw new InvalidOperationException("should not be asked"));
        d.KeyDown(); mic.Say(Audio.Tone(900)); clock.Advance(900); await Task.Delay(50); d.KeyUp(); await d.Idle;
        Assert.Equal(new[] { "Claude, hello. " }, typed);
    }

    [Fact]
    public async Task The_agents_see_it_with_where_the_mouse_was_and_can_wait_for_it()
    {
        var eyes = new PerceptionHub();
        var ear = new ClaudeEar(eyes, () => new PointPx(800, 600));
        var waiting = eyes.WaitAsync(new WatchCondition[] { new SaidCondition { TextContains = "doors" } }, TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        await ear.Hear("Tag the windows");
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted); // not the words it waits for
        await ear.Hear("Select these doors");
        var r = await waiting;
        Assert.True(r.Met);
        var said = eyes.EventsAfter(0).Where(e => e.Kind == PerceptionEvent.Said).ToList();
        Assert.Equal(2, said.Count);
        Assert.Contains("\"Select these doors\"", said[1].Text);
        Assert.Contains("(800, 600)", said[1].Text);
        Assert.Equal(new RectPx(560, 440, 480, 320), Assert.Single(said[1].Regions!));
    }

    [Fact]
    public async Task Talk_on_the_mac_claude_on_the_pc_hears_it()
    {
        var backend = new ClaudeSkydive.Tests.FakeBackend();
        using var arbiter = new Arbiter(backend);
        var eyes = new PerceptionHub();
        var settings = new GestureSettings { Code = "ABCDE-FGHJK", Port = 0, Listen = "127.0.0.1", Monitor = -1 };
        using var receiver = new GestureReceiver(arbiter, eyes, () => new List<RectPx> { new(0, 0, 1920, 1080) }, settings);
        receiver.Start();
        using var sender = new Gestures.GestureSender("127.0.0.1", receiver.Port!.Value, "ABCDE-FGHJK", "mac");
        Assert.True(await sender.SendMessageAsync(VoiceMessages.ToClaude("Open level 3"), default));
        for (var i = 0; i < 100 && !eyes.EventsAfter(0).Any(e => e.Kind == PerceptionEvent.Said); i++) await Task.Delay(20);
        var e = Assert.Single(eyes.EventsAfter(0), e => e.Kind == PerceptionEvent.Said);
        Assert.Contains("on mac: \"Open level 3\"", e.Text);
        Assert.DoesNotContain(backend.Events, x => x.StartsWith("text")); // given to Claude, not typed
    }
}

public class WordListTests
{
    [Fact]
    public void Fixes_are_whole_words_in_any_case()
    {
        var fix = new Dictionary<string, string> { ["rebit"] = "Revit", ["fd 30 s"] = "FD30S" };
        Assert.Equal("Open Revit and set FD30S.", Spoken.Fix("Open rebit and set FD 30 S.", fix));
        Assert.Equal("rebitten", Spoken.Fix("rebitten", fix));
    }

    [Fact]
    public async Task Live_is_told_the_words_to_favour()
    {
        await using var riva = await FakeRiva.StartAsync();
        using var e = new LiveSpeech(new VoiceOptions { ApiKey = "k", GrpcUrl = riva.Url, Words = { "Revit", "Callaghan", " " }, WordBoost = 12 });
        await using var s = await e.StartAsync(default);
        s.Push(Audio.Tone(200));
        await s.FinishAsync(default);
        var ctx = Assert.Single(riva.LastConfig!.Config.SpeechContexts);
        Assert.Equal(new[] { "Revit", "Callaghan", "Claude" }, ctx.Phrases);
        Assert.Equal(12f, ctx.Boost);
    }

    [Fact]
    public async Task Fixes_apply_to_what_is_typed()
    {
        var clock = new Clock();
        var mic = new FakeMic();
        var typed = new List<string>();
        var o = new VoiceOptions { ApiKey = "k" };
        o.Replace["rebit"] = "Revit";
        using var d = new Dictation(new FakeEngine { Heard = _ => "Open rebit." }, mic, null, t => { typed.Add(t); return Task.CompletedTask; }, o, () => clock.Now);
        d.KeyDown(); mic.Say(Audio.Tone(900)); clock.Advance(900); await Task.Delay(50); d.KeyUp(); await d.Idle;
        Assert.Equal(new[] { "Open Revit. " }, typed);
    }
}

public class SettleAtPauseTests
{
    [Fact]
    public void A_pause_is_found_and_a_short_dip_is_not()
    {
        var a = Audio.Concat(Audio.Tone(3000), Audio.Quiet(500), Audio.Tone(2000), Audio.Quiet(100), Audio.Tone(1000));
        var p = Pcm.LastPause(a, 0, a.Length);
        Assert.InRange(p, Pcm.Samples(3000), Pcm.Samples(3500));
        Assert.Equal(-1, Pcm.LastPause(Audio.Concat(Audio.Tone(2000), Audio.Quiet(100), Audio.Tone(2000)), 0, Pcm.Samples(4100)));
    }

    [Fact]
    public async Task Long_talking_with_pauses_leaves_little_for_the_end()
    {
        var up = new FakeUploads();
        using var e = new ChunkSpeech(new VoiceOptions { ApiKey = "k", ChunkIntervalMs = 200 }, handler: up) { SettleAtPauseSeconds = 2 };
        await using var s = await e.StartAsync(default);
        // 2.5 s, pause, 2.5 s, pause, 1 s - pushed as it would be recorded.
        var said = Audio.Concat(Audio.Tone(2500), Audio.Quiet(500), Audio.Tone(2500), Audio.Quiet(500), Audio.Tone(1000));
        for (var i = 0; i < said.Length; i += Pcm.Samples(100)) { s.Push(said.AsSpan(i, Pcm.Samples(100))); await Task.Delay(25); }
        await Task.Delay(400);
        var before = up.Seen.Count;
        var final = await s.FinishAsync(default);
        var last = up.Seen.Skip(before).Single();
        // The final upload is only what came after the last pause, not all 7 s.
        Assert.InRange(last.Samples.Length, Pcm.Samples(1000), Pcm.Samples(1700));
        Assert.Equal(3, final.Split("heard").Length - 1);
    }
}
