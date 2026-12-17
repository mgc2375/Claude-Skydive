using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Riva.Asr;

namespace ClaudeSkydive.Voice.Tests;

/// <summary>
/// A stand-in for NVIDIA's hosted Riva on localhost (HTTP/2, the real protocol): for every 100 ms of audio it
/// answers "word1 word2 ..." as an interim result, and settles a phrase every second of audio.
/// </summary>
internal sealed class FakeRiva : RivaSpeechRecognition.RivaSpeechRecognitionBase, IAsyncDisposable
{
    private WebApplication? _app;
    public string Url { get; private set; } = "";
    public readonly List<string> Calls = new();
    public StreamingRecognitionConfig? LastConfig;
    public Metadata? LastHeaders;
    public int AudioBytes;
    /// <summary>Break the stream after this many audio messages (0 = never).</summary>
    public int BreakAfter;
    public bool Refuse;

    public static async Task<FakeRiva> StartAsync()
    {
        var fake = new FakeRiva();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        b.Services.AddGrpc();
        b.Services.AddSingleton(fake);
        var app = b.Build();
        app.MapGrpcService<FakeRiva>();
        await app.StartAsync();
        fake._app = app;
        fake.Url = app.Urls.First();
        return fake;
    }

    public override async Task StreamingRecognize(IAsyncStreamReader<StreamingRecognizeRequest> requests, IServerStreamWriter<StreamingRecognizeResponse> responses, ServerCallContext context)
    {
        lock (Calls) Calls.Add("stream");
        LastHeaders = context.RequestHeaders;
        if (Refuse) throw new RpcException(new Status(StatusCode.Unauthenticated, "no key"));
        int pieces = 0, words = 0, settledWords = 0, ms = 0, settledMs = 0;
        var phrase = new List<string>();
        await foreach (var r in requests.ReadAllAsync())
        {
            if (r.StreamingConfig is not null) { LastConfig = r.StreamingConfig; continue; }
            AudioBytes += r.AudioContent.Length;
            pieces++;
            if (BreakAfter > 0 && pieces >= BreakAfter) throw new RpcException(new Status(StatusCode.Unavailable, "gone"));
            ms += r.AudioContent.Length / 32;
            while (words * 100 < ms) phrase.Add($"word{++words}");
            var res = new StreamingRecognizeResponse();
            if (ms - settledMs >= 1000)
            {
                res.Results.Add(new StreamingRecognitionResult { IsFinal = true, Alternatives = { new SpeechRecognitionAlternative { Transcript = string.Join(" ", phrase) + "." } } });
                settledMs = ms; settledWords = words; phrase.Clear();
            }
            else
                res.Results.Add(new StreamingRecognitionResult { IsFinal = false, Alternatives = { new SpeechRecognitionAlternative { Transcript = string.Join(" ", phrase) } } });
            await responses.WriteAsync(res);
        }
        if (phrase.Count > 0)
            await responses.WriteAsync(new StreamingRecognizeResponse { Results = { new StreamingRecognitionResult { IsFinal = true, Alternatives = { new SpeechRecognitionAlternative { Transcript = string.Join(" ", phrase) + "." } } } } });
        _ = settledWords;
    }

    public override Task<RecognizeResponse> Recognize(RecognizeRequest request, ServerCallContext context)
    {
        lock (Calls) Calls.Add("recognize");
        return Task.FromResult(new RecognizeResponse { Results = { new SpeechRecognitionResult { Alternatives = { new SpeechRecognitionAlternative { Transcript = $"all {request.Audio.Length / 32} ms" } } } } });
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
