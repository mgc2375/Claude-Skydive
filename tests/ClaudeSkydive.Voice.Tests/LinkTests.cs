using ClaudeSkydive.Gestures;
using ClaudeSkydive.Host;
using ClaudeSkydive.Tests;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Voice.Tests;

public class VoiceTypingTests
{
    [Fact]
    public async Task Dictated_text_is_typed_here_as_you()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        using var typer = new VoiceTyper(arbiter);
        await typer.Type("Hello there.\nThanks. ");
        Assert.Contains(backend.Events, e => e.Contains("text Hello there.\nThanks. "));
        Assert.Contains(arbiter.List(), c => c.Name == "you (voice)");
    }

    [Fact]
    public async Task Talk_on_the_mac_typed_on_the_pc_over_the_paired_link()
    {
        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0 });
        var settings = new GestureSettings { Code = "ABCDE-FGHJK", Port = 0, Listen = "127.0.0.1", Monitor = -1 };
        using var receiver = new GestureReceiver(arbiter, null, () => new List<RectPx> { new(0, 0, 1920, 1080) }, settings);
        receiver.Start();
        using var sender = new GestureSender("127.0.0.1", receiver.Port!.Value, "ABCDE-FGHJK", "mac");

        // The Mac's side: a dictation whose typing goes across the link.
        var mic = new FakeMic();
        var clock = new Clock();
        using var d = new Dictation(new FakeEngine { Heard = _ => "Dear Sam. New line. The drawings are attached." }, mic, null,
            async t => { if (!await sender.SendMessageAsync(VoiceMessages.Text(t), default)) throw new InvalidOperationException("not reachable"); },
            new VoiceOptions { ApiKey = "k" }, () => clock.Now);
        d.KeyDown();
        mic.Say(Audio.Tone(800));
        clock.Advance(800);
        await Task.Delay(50);
        d.KeyUp();
        await d.Idle;
        for (var i = 0; i < 100 && !backend.Events.Any(e => e.StartsWith("text")); i++) await Task.Delay(20);
        Assert.Contains(backend.Events, e => e == "text Dear Sam.\nThe drawings are attached. ");
    }

    [Fact]
    public void Only_real_dictation_is_typed()
    {
        Assert.Null(VoiceMessages.TextOf(new System.Text.Json.Nodes.JsonObject { ["t"] = "voice", ["text"] = "" }));
        Assert.Null(VoiceMessages.TextOf(new System.Text.Json.Nodes.JsonObject { ["t"] = "voice", ["text"] = new string('a', 5000) }));
        Assert.Equal("hi ", VoiceMessages.TextOf(VoiceMessages.Text("hi ")));
    }
}
