using System.Net;
using System.Text;
using ClaudeSkydive.Voice;

namespace ClaudeSkydive.Voice.Tests;

internal static class Audio
{
    /// <summary>A tone loud enough to count as speech.</summary>
    public static short[] Tone(int ms, double hz = 220, double amp = 8000)
    {
        var n = Pcm.Samples(ms);
        var a = new short[n];
        for (var i = 0; i < n; i++) a[i] = (short)(amp * Math.Sin(2 * Math.PI * hz * i / Pcm.Rate));
        return a;
    }
    public static short[] Quiet(int ms) => new short[Pcm.Samples(ms)];
    public static short[] Concat(params short[][] parts) => parts.SelectMany(p => p).ToArray();
}

/// <summary>The HTTPS upload route, answered here: records each upload, answers with a function of its length.</summary>
internal sealed class FakeUploads : HttpMessageHandler
{
    public readonly List<(string FunctionId, string? Auth, string Language, string FileType, short[] Samples)> Seen = new();
    public Func<short[], string> Answer = s => $"heard {s.Length / 16} ms";
    public HttpStatusCode Status = HttpStatusCode.OK;
    /// <summary>Only this many uploads get Status; then they work (-1 = all of them).</summary>
    public int Failures = -1;
    public TimeSpan Delay = TimeSpan.Zero;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = (MultipartFormDataContent)request.Content!;
        short[] samples = Array.Empty<short>();
        string lang = "", type = "";
        foreach (var part in form)
        {
            var name = part.Headers.ContentDisposition?.Name?.Trim('"');
            if (name == "file") { samples = Pcm.FromWav(await part.ReadAsByteArrayAsync(ct)); type = part.Headers.ContentType?.MediaType ?? ""; }
            else if (name == "language") lang = await part.ReadAsStringAsync(ct);
        }
        lock (Seen) Seen.Add((request.Headers.GetValues("function-id").Single(), request.Headers.Authorization?.ToString(), lang, type, samples));
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        if (Status != HttpStatusCode.OK && (Failures < 0 || Interlocked.Decrement(ref Failures) >= 0)) return new HttpResponseMessage(Status) { Content = new StringContent("{\"error\":\"no\"}") };
        var text = Answer(samples);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"text\":{System.Text.Json.JsonSerializer.Serialize(text)},\"usage\":{{\"type\":\"duration\",\"seconds\":1}}}}", Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class FakeMic : IMicrophone
{
    private Action<short[]>? _sink;
    public int Starts, Stops;
    public bool Fail;
    public bool Running => _sink is not null;
    public void Start(Action<short[]> onAudio)
    {
        if (Fail) throw new InvalidOperationException("no microphone here");
        Starts++;
        _sink = onAudio;
    }
    public void Stop() { if (_sink is not null) Stops++; _sink = null; }
    public void Say(short[] samples)
    {
        // As a real microphone does: 100 ms blocks.
        var block = Pcm.Samples(100);
        for (var i = 0; i < samples.Length; i += block) _sink?.Invoke(samples.AsSpan(i, Math.Min(block, samples.Length - i)).ToArray());
    }
    public void Dispose() => Stop();
}

internal sealed class FakeCaption : ICaption
{
    public readonly List<string> Shown = new();
    public int Hides;
    public void Show(string text, CaptionState state) { lock (Shown) Shown.Add($"{state}: {text}"); }
    public void Hide() { lock (Shown) Hides++; }
}

/// <summary>An engine that hears whatever the test says it heard; can fail at start or at the end.</summary>
internal sealed class FakeEngine : ISpeechEngine
{
    public string Name { get; init; } = "fake";
    public Func<int, string> Heard = n => $"heard {n / 16} ms";
    public bool FailStart, FailFinish, FailTranscribe;
    public int Starts, Transcribes;
    public readonly List<int> Received = new();

    public Task<ISpeechSession> StartAsync(CancellationToken ct)
    {
        Starts++;
        if (FailStart) throw new SpeechException($"{Name} unreachable");
        return Task.FromResult<ISpeechSession>(new S(this));
    }

    public Task<string> TranscribeAsync(short[] samples, CancellationToken ct)
    {
        Transcribes++;
        if (FailTranscribe) throw new SpeechException($"{Name} refused");
        return Task.FromResult(Heard(samples.Length));
    }

    private sealed class S : ISpeechSession
    {
        private readonly FakeEngine _e;
        private int _n;
        public event Action<string>? Partial;
        public S(FakeEngine e) { _e = e; }
        public void Push(ReadOnlySpan<short> samples) { _n += samples.Length; Partial?.Invoke(_e.Heard(_n)); }
        public Task<string> FinishAsync(CancellationToken ct)
        {
            lock (_e.Received) _e.Received.Add(_n);
            if (_e.FailFinish) throw new SpeechException($"{_e.Name} broke");
            return Task.FromResult(_e.Heard(_n));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class Clock
{
    public DateTime Now = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    public void Advance(int ms) => Now = Now.AddMilliseconds(ms);
}
