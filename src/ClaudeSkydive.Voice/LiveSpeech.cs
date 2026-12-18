using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Riva.Asr;

namespace ClaudeSkydive.Voice;

/// <summary>
/// Live: NVIDIA's hosted Riva streaming recognition (nemotron-asr-streaming) over gRPC. Audio goes up in
/// 100 ms pieces while you talk; words come back as they are heard, and are settled as each phrase ends.
/// </summary>
public sealed class LiveSpeech : ISpeechEngine, IDisposable
{
    private readonly VoiceOptions _o;
    private readonly GrpcChannel _channel;
    private readonly RivaSpeechRecognition.RivaSpeechRecognitionClient _client;
    public string Name => "live";

    public LiveSpeech(VoiceOptions o, HttpMessageHandler? handler = null)
    {
        _o = o;
        // A plain handler (not gRPC's own balancer): it also works through an HTTP proxy.
        _channel = GrpcChannel.ForAddress(o.GrpcUrl, new GrpcChannelOptions
        {
            HttpHandler = handler ?? new HttpClientHandler(),
            DisposeHttpClient = handler is null,
            MaxReceiveMessageSize = 4 * 1024 * 1024,
        });
        _client = new RivaSpeechRecognition.RivaSpeechRecognitionClient(_channel);
    }

    private Metadata Headers()
    {
        var h = new Metadata { { "function-id", _o.LiveFunctionId } };
        if (_o.HasKey) h.Add("authorization", $"Bearer {_o.ApiKey}");
        return h;
    }

    internal RecognitionConfig Config()
    {
        var c = new RecognitionConfig
        {
            Encoding = AudioEncoding.LinearPcm,
            SampleRateHertz = Pcm.Rate,
            LanguageCode = _o.Language,
            MaxAlternatives = 1,
            AudioChannelCount = 1,
            EnableAutomaticPunctuation = true,
        };
        // Your words, and Claude's name when talking to Claude is on.
        var words = _o.Words.Concat(_o.TalkToClaude ? new[] { "Claude" } : Array.Empty<string>())
            .Select(w => w.Trim()).Where(w => w.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
        if (words.Count > 0) c.SpeechContexts.Add(new SpeechContext { Phrases = { words }, Boost = _o.WordBoost });
        return c;
    }

    public async Task<ISpeechSession> StartAsync(CancellationToken ct)
    {
        if (!_o.HasKey) throw new SpeechException("no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json).");
        ct.ThrowIfCancellationRequested();
        var call = _client.StreamingRecognize(Headers(), cancellationToken: CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeout.CancelAfter(_o.LiveConnectTimeoutMs);
            // The first write needs the connection: a service that cannot be reached shows here.
            await call.RequestStream.WriteAsync(new StreamingRecognizeRequest
            {
                StreamingConfig = new StreamingRecognitionConfig { Config = Config(), InterimResults = true },
            }, timeout.Token).ConfigureAwait(false);
        }
        // Let go before it connected (a tap): that says nothing about the service. gRPC reports it as its own error.
        catch (Exception ex) when (ex is RpcException or OperationCanceledException && ct.IsCancellationRequested) { call.Dispose(); throw new OperationCanceledException(ct); }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException && timeout.IsCancellationRequested) { call.Dispose(); throw new SpeechException($"live speech did not answer within {_o.LiveConnectTimeoutMs} ms", ex); }
        catch (RpcException ex) { call.Dispose(); throw new SpeechException($"live speech unavailable: {ex.StatusCode} {ex.Status.Detail}", ex); }
        catch (HttpRequestException ex) { call.Dispose(); throw new SpeechException($"live speech unavailable: {ex.Message}", ex); }
        var session = new Session(call, TimeSpan.FromMilliseconds(_o.LiveFinishTimeoutMs));
        session.Push(new short[Pcm.Samples(Math.Max(0, _o.LiveLeadMs))]);
        return session;
    }

    public async Task<string> TranscribeAsync(short[] samples, CancellationToken ct)
    {
        if (!_o.HasKey) throw new SpeechException("no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json).");
        try
        {
            var r = await _client.RecognizeAsync(new RecognizeRequest { Config = Config(), Audio = ByteString.CopyFrom(Pcm.Bytes(samples)) },
                Headers(), DateTime.UtcNow.AddSeconds(60), ct).ConfigureAwait(false);
            return Words.Join(r.Results.Select(x => x.Alternatives.FirstOrDefault()?.Transcript ?? ""));
        }
        catch (RpcException ex) { throw new SpeechException($"speech service: {ex.StatusCode} {ex.Status.Detail}", ex); }
    }

    public void Dispose() => _channel.Dispose();

    private sealed class Session : ISpeechSession
    {
        private readonly AsyncDuplexStreamingCall<StreamingRecognizeRequest, StreamingRecognizeResponse> _call;
        private readonly Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly List<string> _final = new();
        private string _interim = "";
        private readonly Task _writer, _reader;
        private readonly CancellationTokenSource _cts = new();
        public event Action<string>? Partial;

        private readonly TimeSpan _finishWithin;

        public Session(AsyncDuplexStreamingCall<StreamingRecognizeRequest, StreamingRecognizeResponse> call, TimeSpan finishWithin)
        {
            _call = call;
            _finishWithin = finishWithin;
            _writer = Task.Run(WriteLoop);
            _reader = Task.Run(ReadLoop);
        }

        public void Push(ReadOnlySpan<short> samples)
        {
            if (samples.Length > 0) _audio.Writer.TryWrite(Pcm.Bytes(samples));
        }

        /// <summary>Audio goes up in pieces of about 100 ms (what the service is tuned for).</summary>
        private async Task WriteLoop()
        {
            var piece = new MemoryStream();
            var size = Pcm.Samples(100) * 2;
            async Task Send()
            {
                await _call.RequestStream.WriteAsync(new StreamingRecognizeRequest { AudioContent = ByteString.CopyFrom(piece.GetBuffer(), 0, (int)piece.Length) }, _cts.Token).ConfigureAwait(false);
                piece.SetLength(0);
            }
            while (await _audio.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                // Short blocks that are already waiting go together. (Not by asking the channel how many wait:
                // a single-reader one cannot say, and throws.)
                while (_audio.Reader.TryRead(out var b))
                {
                    piece.Write(b);
                    if (piece.Length >= size) await Send().ConfigureAwait(false);
                }
                if (piece.Length > 0) await Send().ConfigureAwait(false);
            }
            await _call.RequestStream.CompleteAsync().ConfigureAwait(false);
        }

        private async Task ReadLoop()
        {
            await foreach (var resp in _call.ResponseStream.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                string now;
                lock (_final)
                {
                    var interim = new List<string>();
                    foreach (var r in resp.Results)
                    {
                        var t = r.Alternatives.FirstOrDefault()?.Transcript ?? "";
                        if (r.IsFinal) { _final.Add(t); _interim = ""; }
                        else interim.Add(t);
                    }
                    if (interim.Count > 0) _interim = Words.Join(interim);
                    now = Words.Join(_final.Append(_interim));
                }
                Partial?.Invoke(now);
            }
        }

        public async Task<string> FinishAsync(CancellationToken ct)
        {
            _audio.Writer.TryComplete();
            using var reg = ct.Register(() => _cts.Cancel());
            // Never wait on a call that has gone quiet, or whose sending side has died: the fallback still has time.
            var late = false;
            using var limit = new CancellationTokenSource(_finishWithin);
            using var regLate = limit.Token.Register(() => { late = true; _cts.Cancel(); });
            // When the service ends the call, the sending side only learns "the call is over": the reading side has the reason.
            Exception? failed = null;
            try { await _writer.ConfigureAwait(false); } catch (Exception ex) { failed = ex; }
            try { await _reader.ConfigureAwait(false); } catch (Exception ex) { failed = ex is RpcException || failed is null ? ex : failed; }
            switch (failed)
            {
                case null: break;
                case not null when ct.IsCancellationRequested: throw new OperationCanceledException(ct);
                case not null when late: throw new SpeechException($"live speech did not finish within {_finishWithin.TotalMilliseconds:0} ms", failed);
                case RpcException rpc: throw new SpeechException($"live speech failed: {rpc.StatusCode} {rpc.Status.Detail}", rpc);
                default: throw new SpeechException($"live speech failed: {failed.Message}", failed);
            }
            lock (_final) return Words.Join(_final.Append(_interim));
        }

        /// <summary>True once the stream has broken (the caller switches to the fallback).</summary>
        public bool Broken => _writer.IsFaulted || _reader.IsFaulted;

        public async ValueTask DisposeAsync()
        {
            _audio.Writer.TryComplete();
            _cts.Cancel();
            try { await Task.WhenAll(_writer, _reader).ConfigureAwait(false); } catch { }
            _call.Dispose();
            _cts.Dispose();
        }
    }
}
