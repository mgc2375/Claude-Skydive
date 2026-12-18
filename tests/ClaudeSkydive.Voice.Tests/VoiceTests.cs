using System.Net;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Voice.Tests;

public class PcmTests
{
    [Fact]
    public void Wav_round_trips()
    {
        var a = Audio.Tone(250);
        var wav = Pcm.Wav(a);
        Assert.Equal(44 + a.Length * 2, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(a, Pcm.FromWav(wav));
    }

    [Theory]
    [InlineData(48000, 2)]
    [InlineData(44100, 1)]
    [InlineData(8000, 1)]
    [InlineData(16000, 1)]
    public void Any_microphone_becomes_16k_mono_with_the_pitch_kept(int rate, int channels)
    {
        var conv = new Pcm.Converter(rate, channels);
        var output = new List<short>();
        // One second of 440 Hz, in blocks the size a microphone delivers.
        var block = rate / 100;
        for (var start = 0; start < rate; start += block)
        {
            var f = new float[block * channels];
            for (var i = 0; i < block; i++)
                for (var c = 0; c < channels; c++) f[i * channels + c] = 0.5f * (float)Math.Sin(2 * Math.PI * 440 * (start + i) / rate);
            output.AddRange(conv.Convert(f));
        }
        Assert.InRange(output.Count, 15990, 16010);
        // Zero crossings give the pitch: 440 Hz = 880 a second.
        var crossings = 0;
        for (var i = 1; i < output.Count; i++) if ((output[i - 1] < 0) != (output[i] < 0)) crossings++;
        Assert.InRange(crossings, 870, 890);
        Assert.InRange(Pcm.Rms(output.Skip(100).ToArray()), 0.5 * 32767 * 0.65, 0.5 * 32767 * 0.75);
    }

    [Fact]
    public void The_cut_falls_in_the_pause()
    {
        var a = Audio.Concat(Audio.Tone(1000), Audio.Quiet(300), Audio.Tone(700));
        var cut = Pcm.QuietestPoint(a, 0, a.Length);
        Assert.InRange(cut, Pcm.Samples(1000), Pcm.Samples(1300));
    }
}

public class SpokenTests
{
    [Theory]
    [InlineData("Hello there.", "Hello there. ")]
    [InlineData("  ", "")]
    [InlineData("Dear Sam. New line. Thanks for the drawings.", "Dear Sam.\nThanks for the drawings. ")]
    [InlineData("First point, new paragraph, second point.", "First point\n\nSecond point. ")]
    [InlineData("Send it to the client. Scratch that.", "")]
    [InlineData("I said scratch that is fine", "I said scratch that is fine ")]
    public void Commands_and_spacing(string heard, string typed) => Assert.Equal(typed, Spoken.ToTyped(heard, commands: true, trailingSpace: true));

    [Fact]
    public void Commands_off_types_the_words()
    {
        Assert.Equal("Hello. New line. World.", Spoken.ToTyped("Hello. New line. World.", commands: false, trailingSpace: false));
    }
}

public class RateGateTests
{
    [Fact]
    public void Updates_leave_room_for_final_texts()
    {
        var clock = new Clock();
        var g = new RateGate(5, () => clock.Now);
        Assert.True(g.TryTake(reserve: 3));
        Assert.True(g.TryTake(reserve: 3));
        Assert.False(g.TryTake(reserve: 3)); // 2 used + 3 kept back = the limit
        Assert.True(g.TryTake());
        Assert.Equal(2, g.Left);
        clock.Advance(60_000);
        Assert.Equal(5, g.Left);
    }
}

public class ChunkSpeechTests
{
    private static VoiceOptions Options() => new() { ApiKey = "k", ChunkIntervalMs = 200 };

    [Fact]
    public async Task Uploads_are_wav_with_the_function_and_key()
    {
        var up = new FakeUploads();
        using var e = new ChunkSpeech(Options(), handler: up);
        var text = await e.TranscribeAsync(Audio.Tone(1500), default);
        Assert.Equal("heard 1500 ms", text);
        var s = Assert.Single(up.Seen);
        Assert.Equal("1598d209-5e27-4d3c-8079-4751568b1081", s.FunctionId);
        Assert.Equal("Bearer k", s.Auth);
        Assert.Equal("en-US", s.Language);
        Assert.Equal("audio/wav", s.FileType);
        Assert.Equal(Pcm.Samples(1500), s.Samples.Length);
    }

    [Fact]
    public async Task Words_appear_while_talking_and_the_end_is_settled_from_everything()
    {
        var up = new FakeUploads();
        using var e = new ChunkSpeech(Options(), handler: up);
        await using var s = await e.StartAsync(default);
        var partials = new List<string>();
        s.Partial += p => { lock (partials) partials.Add(p); };
        for (var i = 0; i < 12; i++) { s.Push(Audio.Tone(100)); await Task.Delay(100); }
        var final = await s.FinishAsync(default);
        Assert.Equal("heard 1200 ms", final);
        lock (partials)
        {
            Assert.NotEmpty(partials);
            Assert.All(partials, p => Assert.StartsWith("heard ", p));
        }
        // Every upload starts from the beginning of what was said; the last one has all of it.
        Assert.Equal(Pcm.Samples(1200), up.Seen[^1].Samples.Length);
    }

    [Fact]
    public async Task Long_talking_is_settled_in_pieces_cut_at_pauses()
    {
        var up = new FakeUploads();
        using var e = new ChunkSpeech(Options(), handler: up) { PieceSeconds = 2 };
        // 1.8 s talking, a pause, 1.5 s talking: the cut must fall in the pause.
        var said = Audio.Concat(Audio.Tone(1800), Audio.Quiet(200), Audio.Tone(1500));
        var text = await e.TranscribeAsync(said, default);
        Assert.Equal(2, up.Seen.Count);
        Assert.InRange(up.Seen[0].Samples.Length, Pcm.Samples(1800), Pcm.Samples(2000));
        Assert.Equal(said.Length, up.Seen.Sum(x => x.Samples.Length));
        Assert.Equal($"heard {up.Seen[0].Samples.Length / 16} ms heard {up.Seen[1].Samples.Length / 16} ms", text);
    }

    [Fact]
    public async Task A_refusal_says_what_the_service_answered()
    {
        var up = new FakeUploads { Status = HttpStatusCode.BadGateway };
        using var e = new ChunkSpeech(Options(), handler: up);
        var ex = await Assert.ThrowsAsync<SpeechException>(() => e.TranscribeAsync(Audio.Tone(500), default));
        Assert.Contains("502", ex.Message);
    }

    [Fact]
    public async Task A_passing_error_is_tried_again()
    {
        var up = new FakeUploads { Status = HttpStatusCode.NotFound, Failures = 2 };
        using var e = new ChunkSpeech(Options(), handler: up);
        Assert.Equal("heard 500 ms", await e.TranscribeAsync(Audio.Tone(500), default));
        Assert.Equal(3, up.Seen.Count);
    }

    [Fact]
    public async Task No_key_no_audio_sent()
    {
        var up = new FakeUploads();
        using var e = new ChunkSpeech(new VoiceOptions(), handler: up);
        await Assert.ThrowsAsync<SpeechException>(() => e.StartAsync(default));
        Assert.Empty(up.Seen);
    }
}

public class LiveSpeechTests
{
    [Fact]
    public async Task Streams_audio_and_reads_words_as_they_come()
    {
        await using var riva = await FakeRiva.StartAsync();
        using var e = new LiveSpeech(new VoiceOptions { LiveLeadMs = 0, ApiKey = "k", GrpcUrl = riva.Url });
        await using var s = await e.StartAsync(default);
        var partials = new List<string>();
        s.Partial += p => { lock (partials) partials.Add(p); };
        for (var i = 0; i < 25; i++) { s.Push(Audio.Tone(100)); await Task.Delay(5); }
        var final = await s.FinishAsync(default);
        // 2.5 s: two settled phrases of 10 words and the last 5.
        Assert.Equal(string.Join(" ", Enumerable.Range(1, 10).Select(i => $"word{i}")) + ". "
                   + string.Join(" ", Enumerable.Range(11, 10).Select(i => $"word{i}")) + ". "
                   + string.Join(" ", Enumerable.Range(21, 5).Select(i => $"word{i}")) + ".", final);
        lock (partials) Assert.Contains(partials, p => p.StartsWith("word1 word2") && !p.Contains('.'));
        Assert.Equal(Pcm.Samples(2500) * 2, riva.AudioBytes);
        Assert.Equal(16000, riva.LastConfig!.Config.SampleRateHertz);
        Assert.Equal("en-US", riva.LastConfig.Config.LanguageCode);
        Assert.True(riva.LastConfig.InterimResults);
        Assert.True(riva.LastConfig.Config.EnableAutomaticPunctuation);
        Assert.Equal("bb0837de-8c7b-481f-9ec8-ef5663e9c1fa", riva.LastHeaders!.GetValue("function-id"));
        Assert.Equal("Bearer k", riva.LastHeaders.GetValue("authorization"));
    }

    [Fact]
    public async Task A_service_that_refuses_fails_at_start_or_finish_with_the_reason()
    {
        await using var riva = await FakeRiva.StartAsync();
        riva.Refuse = true;
        using var e = new LiveSpeech(new VoiceOptions { ApiKey = "k", GrpcUrl = riva.Url });
        var ex = await Assert.ThrowsAsync<SpeechException>(async () =>
        {
            await using var s = await e.StartAsync(default);
            s.Push(Audio.Tone(300));
            await s.FinishAsync(default);
        });
        Assert.Contains("Unauthenticated", ex.Message);
    }

    [Fact]
    public async Task Nothing_listening_fails_fast()
    {
        // A port nobody listens on.
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        using var e = new LiveSpeech(new VoiceOptions { ApiKey = "k", GrpcUrl = $"http://127.0.0.1:{port}", LiveConnectTimeoutMs = 2000 });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SpeechException>(() => e.StartAsync(default));
        Assert.True(sw.ElapsedMilliseconds < 2500, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Contains("live speech", ex.Message);
    }
}

public class AutoSpeechTests
{
    [Fact]
    public async Task Live_when_it_works()
    {
        var live = new FakeEngine { Name = "live" };
        var chunks = new FakeEngine { Name = "chunks" };
        var auto = new AutoSpeech(live, chunks);
        await using var s = await auto.StartAsync(default);
        s.Push(Audio.Tone(500));
        Assert.Equal("heard 500 ms", await s.FinishAsync(default));
        Assert.Equal("live", auto.Using);
        Assert.Equal(0, chunks.Starts);
    }

    [Fact]
    public async Task Fallback_when_live_cannot_connect_and_live_again_later()
    {
        var clock = new Clock();
        var live = new FakeEngine { Name = "live", FailStart = true };
        var chunks = new FakeEngine { Name = "chunks" };
        var said = new List<string>();
        var auto = new AutoSpeech(live, chunks, () => clock.Now);
        auto.Said += said.Add;
        await (await auto.StartAsync(default)).DisposeAsync();
        Assert.Equal("chunks", auto.Using);
        Assert.Contains(said, m => m.Contains("live unreachable") && m.Contains("using chunks"));
        // Straight to the fallback for a while: no waiting on live each time.
        await (await auto.StartAsync(default)).DisposeAsync();
        Assert.Equal(1, live.Starts);
        clock.Advance((int)AutoSpeech.RetryLiveAfter.TotalMilliseconds + 1);
        live.FailStart = false;
        await (await auto.StartAsync(default)).DisposeAsync();
        Assert.Equal("live", auto.Using);
    }

    [Fact]
    public async Task Live_breaking_part_way_loses_nothing()
    {
        var live = new FakeEngine { Name = "live", FailFinish = true };
        var chunks = new FakeEngine { Name = "chunks" };
        var auto = new AutoSpeech(live, chunks);
        await using var s = await auto.StartAsync(default);
        s.Push(Audio.Tone(700));
        s.Push(Audio.Tone(800));
        Assert.Equal("heard 1500 ms", await s.FinishAsync(default));
        Assert.Equal(1, chunks.Transcribes); // all of it, from the copy
    }

    [Fact]
    public async Task When_the_fallback_fails_too_live_hears_all_of_it()
    {
        var clock = new Clock();
        var live = new FakeEngine { Name = "live", FailStart = true };
        var chunks = new FakeEngine { Name = "chunks", FailFinish = true, FailTranscribe = true };
        var auto = new AutoSpeech(live, chunks, () => clock.Now);
        await using var s = await auto.StartAsync(default); // live is down: the uploads
        s.Push(Audio.Tone(700));
        live.FailStart = false;                             // and back by the end
        Assert.Equal("heard 700 ms", await s.FinishAsync(default));
    }

    [Fact]
    public async Task A_tap_while_connecting_does_not_put_live_aside()
    {
        var o = new VoiceOptions { ApiKey = "k", GrpcUrl = "http://127.0.0.1:1", LiveConnectTimeoutMs = 10_000 };
        var said = new List<string>();
        using var auto = new AutoSpeech(new LiveSpeech(o, new NeverConnects()), new FakeEngine { Name = "chunks" });
        auto.Said += said.Add;
        using var tap = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auto.StartAsync(tap.Token));
        Assert.Empty(said);
        Assert.NotEqual("chunks", auto.Using);
    }

    private sealed class NeverConnects : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task With_the_real_engines_a_live_stream_that_breaks_is_finished_by_the_fallback()
    {
        await using var riva = await FakeRiva.StartAsync();
        riva.BreakAfter = 5;
        var o = new VoiceOptions { ApiKey = "k", GrpcUrl = riva.Url, ChunkIntervalMs = 5000 };
        var up = new FakeUploads();
        using var auto = new AutoSpeech(new LiveSpeech(o), new ChunkSpeech(o, handler: up));
        await using var s = await auto.StartAsync(default);
        for (var i = 0; i < 15; i++) { s.Push(Audio.Tone(100)); await Task.Delay(10); }
        Assert.Equal("heard 1500 ms", await s.FinishAsync(default));
        Assert.Equal(Pcm.Samples(1500), Assert.Single(up.Seen).Samples.Length);
    }

    [Fact]
    public async Task A_live_service_that_goes_quiet_is_finished_by_the_fallback()
    {
        await using var riva = await FakeRiva.StartAsync();
        riva.Stall = true;
        var o = new VoiceOptions { ApiKey = "k", GrpcUrl = riva.Url, ChunkIntervalMs = 5000, LiveFinishTimeoutMs = 300 };
        var up = new FakeUploads();
        using var auto = new AutoSpeech(new LiveSpeech(o), new ChunkSpeech(o, handler: up));
        await using var s = await auto.StartAsync(default);
        for (var i = 0; i < 10; i++) s.Push(Audio.Tone(100));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("heard 1000 ms", await s.FinishAsync(ct.Token));
        Assert.False(ct.IsCancellationRequested); // the fallback had time left to answer in
    }

    /// <summary>Microphones give what they like: 85 ms, 93 ms... not the service's 100 ms.</summary>
    [Theory]
    [InlineData(37)]
    [InlineData(85)]
    [InlineData(130)]
    public async Task Live_takes_whatever_blocks_the_microphone_gives(int ms)
    {
        await using var riva = await FakeRiva.StartAsync();
        using var e = new LiveSpeech(new VoiceOptions { ApiKey = "k", GrpcUrl = riva.Url });
        await using var s = await e.StartAsync(default);
        for (var i = 0; i < 12; i++) { s.Push(Audio.Tone(ms)); await Task.Delay(5); }
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await s.FinishAsync(ct.Token);
        Assert.Equal((Pcm.Samples(300) + 12 * Pcm.Samples(ms)) * 2, riva.AudioBytes); // the silence in front, then every sample, none twice
    }

    [Fact]
    public async Task With_the_real_engines_a_dead_live_service_falls_back_to_uploads()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var o = new VoiceOptions { ApiKey = "k", GrpcUrl = $"http://127.0.0.1:{port}", LiveConnectTimeoutMs = 1500, ChunkIntervalMs = 200 };
        var up = new FakeUploads();
        using var auto = new AutoSpeech(new LiveSpeech(o), new ChunkSpeech(o, handler: up));
        await using var s = await auto.StartAsync(default);
        s.Push(Audio.Tone(900));
        Assert.Equal("heard 900 ms", await s.FinishAsync(default));
        Assert.Equal("chunks", auto.Using);
    }
}

public class DictationTests
{
    private sealed class Rig : IDisposable
    {
        public readonly Clock Clock = new();
        public readonly FakeMic Mic = new();
        public readonly FakeCaption Caption = new();
        public readonly FakeEngine Engine = new();
        public readonly List<string> Typed = new();
        public readonly List<string> Sent = new();
        public string? SendFails;
        public readonly List<string> Said = new();
        public readonly Dictation D;
        public Rig(VoiceOptions? o = null)
        {
            D = new Dictation(Engine, Mic, Caption, t => { lock (Typed) Typed.Add(t); return Task.CompletedTask; },
                o ?? new VoiceOptions { ApiKey = "k", KeepMicSeconds = 60 }, () => Clock.Now,
                toChat: t => { if (SendFails is { } why) throw new InvalidOperationException(why); lock (Sent) Sent.Add(t); return Task.CompletedTask; });
            D.Said += m => { lock (Said) Said.Add(m); };
        }
        public async Task Talk(int ms, int holdMs = -1)
        {
            D.KeyDown();
            Mic.Say(Audio.Tone(ms));
            Clock.Advance(holdMs < 0 ? ms : holdMs);
            await WaitFor(() => Engine.Starts > 0 || Said.Count > 0);
            D.KeyUp();
            await D.Idle;
        }
        public void DoubleTap(bool chat)
        {
            for (var i = 0; i < 2; i++) { D.KeyDown(chat); Clock.Advance(100); D.KeyUp(); Clock.Advance(100); }
        }
        public void Dispose() => D.Dispose();
    }

    [Fact]
    public async Task The_claude_key_sends_and_does_not_type()
    {
        using var r = new Rig();
        r.D.KeyDown(chat: true);
        r.Mic.Say(Audio.Tone(1000));
        r.Clock.Advance(1000);
        r.D.KeyUp();
        await r.D.Idle;
        Assert.Equal(new[] { "heard 1000 ms" }, r.Sent); // no trailing space
        Assert.Empty(r.Typed);
    }

    [Fact]
    public async Task Listening_on_sends_at_each_pause_until_a_tap()
    {
        using var r = new Rig();
        r.DoubleTap(chat: true);
        Assert.True(r.D.Listening);
        r.Mic.Say(Audio.Quiet(5000));
        var before = r.Engine.Starts; // the first tap may have opened one
        await Task.Delay(50);
        Assert.True(r.Engine.Starts <= 1 && r.Engine.Starts >= before, "silence is not sent anywhere");
        r.Mic.Say(Audio.Concat(Audio.Tone(1000), Audio.Quiet(600), Audio.Tone(400), Audio.Quiet(1500))); // a short pause is thinking
        await WaitFor(() => r.Sent.Count == 1);
        r.Mic.Say(Audio.Concat(Audio.Tone(700), Audio.Quiet(1500)));
        await WaitFor(() => r.Sent.Count == 2);
        Assert.Equal(2, r.Sent.Count);
        Assert.Empty(r.Typed);
        r.D.KeyDown(chat: true);
        r.D.KeyUp();
        Assert.False(r.D.Listening);
        r.Mic.Say(Audio.Concat(Audio.Tone(1000), Audio.Quiet(1500)));
        await r.D.Idle;
        Assert.Equal(2, r.Sent.Count);
    }

    [Theory]
    [InlineData("Stop listening.", false)]
    [InlineData("Um, uh.", true)]
    public async Task Listening_on_sends_neither_fillers_nor_its_own_stop_word(string heard, bool goesOn)
    {
        using var r = new Rig();
        r.Engine.Heard = _ => heard;
        r.DoubleTap(chat: true);
        r.Mic.Say(Audio.Concat(Audio.Tone(800), Audio.Quiet(1500)));
        await WaitFor(() => r.Said.Any(m => m.Contains("nothing to send") || m.Contains("stopped by voice")));
        Assert.Empty(r.Sent);
        Assert.Equal(goesOn, r.D.Listening);
    }

    [Fact]
    public async Task Steady_noise_is_not_a_voice()
    {
        using var r = new Rig();
        r.DoubleTap(chat: true);
        r.Mic.Say(Audio.Tone(4000, amp: 900)); // a fan, louder than a quiet room
        r.Mic.Say(Audio.Concat(Audio.Tone(1000), Audio.Tone(2000, amp: 900)));
        await WaitFor(() => r.Sent.Count > 0);
        Assert.Single(r.Sent);
    }

    [Fact]
    public async Task A_message_that_could_not_be_sent_is_said_plainly()
    {
        using var r = new Rig { SendFails = "the Claude app is not open" };
        r.D.KeyDown(chat: true);
        r.Mic.Say(Audio.Tone(1000));
        r.Clock.Advance(1000);
        r.D.KeyUp();
        await r.D.Idle;
        Assert.Contains(r.Caption.Shown, s => s.StartsWith("Error: Could not send it to Claude: the Claude app is not open"));
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
    }

    [Fact]
    public async Task Hold_talk_release_types_the_words()
    {
        using var r = new Rig();
        await r.Talk(1000);
        Assert.Equal(new[] { "heard 1000 ms " }, r.Typed);
        Assert.Equal(1, r.Mic.Starts);
        Assert.Contains(r.Caption.Shown, s => s.StartsWith("Listening"));
    }

    [Fact]
    public async Task The_last_word_is_kept_when_the_key_comes_up_early()
    {
        using var r = new Rig();
        r.D.KeyDown();
        r.Mic.Say(Audio.Tone(1000));
        r.Clock.Advance(1000);
        r.D.KeyUp();
        r.Mic.Say(Audio.Tone(200)); // still saying it
        await r.D.Idle;
        Assert.Equal(new[] { "heard 1200 ms " }, r.Typed);
    }

    [Fact]
    public async Task A_tap_or_a_shortcut_types_nothing()
    {
        using var r = new Rig();
        await r.Talk(100, holdMs: 100); // shorter than min_hold_ms
        r.D.KeyDown();
        r.Mic.Say(Audio.Tone(600));
        r.Clock.Advance(600);
        r.D.Cancel(); // e.g. right ctrl + C
        r.D.KeyUp();
        await r.D.Idle;
        Assert.Empty(r.Typed);
    }

    [Fact]
    public async Task Silence_sends_nothing_for_a_final_text()
    {
        using var r = new Rig();
        r.D.KeyDown();
        r.Mic.Say(Audio.Quiet(1000));
        r.Clock.Advance(1000);
        await WaitFor(() => r.Engine.Starts > 0);
        r.D.KeyUp();
        await r.D.Idle;
        Assert.Empty(r.Typed);
        Assert.Empty(r.Engine.Received);
    }

    [Fact]
    public async Task The_moment_before_the_press_is_kept_once_the_mic_is_open()
    {
        using var r = new Rig();
        await r.Talk(500);
        // Mic still open: what is said just before the next press goes with it (at most 300 ms).
        r.Mic.Say(Audio.Tone(1000));
        await r.Talk(500);
        Assert.Equal("heard 800 ms ", r.Typed[1]);
        Assert.Equal(1, r.Mic.Starts);
    }

    [Fact]
    public async Task Dictations_are_typed_in_the_order_spoken()
    {
        using var r = new Rig();
        var slow = true;
        r.Engine.Heard = n => { if (slow && n > Pcm.Samples(900)) Thread.Sleep(300); return $"heard {n / 16} ms"; };
        await r.Talk(1000).ConfigureAwait(false);
        slow = false;
        await r.Talk(400);
        Assert.Equal(new[] { "heard 1000 ms ", "heard 400 ms " }, r.Typed);
    }

    [Fact]
    public async Task No_microphone_is_said_plainly()
    {
        using var r = new Rig();
        r.Mic.Fail = true;
        r.D.KeyDown();
        Assert.False(r.D.Active);
        Assert.Contains(r.Said, m => m.Contains("no microphone"));
        Assert.Contains(r.Caption.Shown, s => s.StartsWith("Error"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_mic_closes_after_the_keep_time()
    {
        using var r = new Rig(new VoiceOptions { ApiKey = "k", KeepMicSeconds = 0 });
        await r.Talk(500);
        await WaitFor(() => !r.Mic.Running);
        Assert.False(r.Mic.Running);
    }

    [Fact]
    public async Task A_service_that_cannot_be_reached_is_shown_and_nothing_typed()
    {
        using var r = new Rig();
        r.Engine.FailStart = true;
        await r.Talk(800);
        Assert.Empty(r.Typed);
        Assert.Contains(r.Said, m => m.Contains("unreachable"));
        Assert.Contains(r.Caption.Shown, s => s.StartsWith("Error"));
    }
}

/// <summary>Against NVIDIA itself, when VOICE_SAMPLE names a 16 kHz mono WAV and a key is set (NVIDIA_API_KEY).</summary>
public class NvidiaVoiceTests
{
    [Fact]
    public async Task Uploads_transcribe_a_real_recording()
    {
        var path = Environment.GetEnvironmentVariable("VOICE_SAMPLE");
        var key = Environment.GetEnvironmentVariable("NVIDIA_API_KEY");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(key)) return;
        using var e = new ChunkSpeech(new VoiceOptions { ApiKey = key, ChunkIntervalMs = 500 });
        var samples = Pcm.FromWav(File.ReadAllBytes(path));
        await using var s = await e.StartAsync(default);
        var partials = new List<(long Ms, string Text)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        s.Partial += p => { lock (partials) partials.Add((sw.ElapsedMilliseconds, p)); };
        for (var i = 0; i < samples.Length; i += Pcm.Samples(100))
        {
            s.Push(samples.AsSpan(i, Math.Min(Pcm.Samples(100), samples.Length - i)));
            await Task.Delay(100);
        }
        var talked = sw.ElapsedMilliseconds;
        var final = await s.FinishAsync(default);
        var after = sw.ElapsedMilliseconds - talked;
        lock (partials) foreach (var (ms, t) in partials) Console.WriteLine($"{ms,6} ms: {t}");
        Console.WriteLine($"final {after} ms after talking stopped: {final}");
        Assert.False(string.IsNullOrWhiteSpace(final));
        Assert.NotEmpty(partials);
    }
}
