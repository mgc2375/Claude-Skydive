using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Voice;

/// <summary>
/// The fallback: plain HTTPS uploads to NVIDIA's hosted parakeet-ctc-1.1b-asr. While you talk, what has been
/// said so far is sent again every half second or so and the words on screen are replaced; when you stop, the
/// whole stretch is sent once more for the final text. Long talking is cut at a pause into pieces of about 20 s,
/// each settled once. Measured: 0.4-0.8 s an answer, every word right on a known recording.
/// </summary>
public sealed class ChunkSpeech : ISpeechEngine, IDisposable
{
    private readonly VoiceOptions _o;
    private readonly HttpClient _http;
    private readonly RateGate _gate;
    public string Name => "chunks";
    /// <summary>Pieces longer than this are settled at the quietest moment of their last few seconds.</summary>
    internal int PieceSeconds { get; set; } = 20;
    /// <summary>Once a piece is this long, it is settled at the next real pause: the final text then only waits for the last bit.</summary>
    internal int SettleAtPauseSeconds { get; set; } = 6;
    /// <summary>Requests kept back for final texts while updates are being sent.</summary>
    internal const int Reserve = 3;
    /// <summary>More tries for an upload that failed for a passing reason.</summary>
    internal const int Retries = 2;

    public ChunkSpeech(VoiceOptions o, RateGate? gate = null, HttpMessageHandler? handler = null)
    {
        _o = o;
        _gate = gate ?? new RateGate(o.RequestsPerMinute);
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public RateGate Gate => _gate;

    public Task<ISpeechSession> StartAsync(CancellationToken ct)
    {
        if (!_o.HasKey) throw new SpeechException("no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json).");
        return Task.FromResult<ISpeechSession>(new Session(this));
    }

    public async Task<string> TranscribeAsync(short[] samples, CancellationToken ct)
    {
        var parts = new List<string>();
        var start = 0;
        var piece = Pcm.Samples(PieceSeconds * 1000);
        while (samples.Length - start > piece)
        {
            var cut = Pcm.QuietestPoint(samples, start + piece * 3 / 4, start + piece);
            await _gate.TakeAsync(ct).ConfigureAwait(false);
            parts.Add(await PostAsync(samples.AsMemory(start, cut - start), ct).ConfigureAwait(false));
            start = cut;
        }
        if (samples.Length - start >= Pcm.Samples(200))
        {
            await _gate.TakeAsync(ct).ConfigureAwait(false);
            parts.Add(await PostAsync(samples.AsMemory(start), ct).ConfigureAwait(false));
        }
        return Words.Join(parts);
    }

    /// <summary>One upload: a WAV of these samples, the text back.</summary>
    internal async Task<string> PostAsync(ReadOnlyMemory<short> samples, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var file = new ByteArrayContent(Pcm.Wav(samples.Span));
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            using var form = new MultipartFormDataContent { { file, "file", "audio.wav" }, { new StringContent(_o.Language), "language" } };
            using var req = new HttpRequestMessage(HttpMethod.Post, _o.HttpUrl) { Content = form };
            req.Headers.Add("function-id", _o.ChunkFunctionId);
            if (_o.HasKey) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.ApiKey);
            HttpResponseMessage res;
            try { res = await _http.SendAsync(req, ct).ConfigureAwait(false); }
            catch (HttpRequestException) when (attempt < Retries) { await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false); continue; }
            catch (HttpRequestException ex) { throw new SpeechException($"speech service unreachable: {ex.Message}", ex); }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new SpeechException("speech service did not answer within 30 s", ex); }
            using (res)
            {
                var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                // A 404 too: NVIDIA answers "no existing session found" now and then, and the next try works.
                if (attempt < Retries && (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.NotFound || (int)res.StatusCode >= 500))
                {
                    var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromMilliseconds(300 * (attempt + 1));
                    await Task.Delay(wait > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : wait, ct).ConfigureAwait(false);
                    continue;
                }
                if (!res.IsSuccessStatusCode)
                    throw new SpeechException($"speech service answered {(int)res.StatusCode}: {(body.Length > 200 ? body[..200] : body)}");
                try { return (JsonNode.Parse(body)?["text"]?.GetValue<string>() ?? "").Trim(); }
                catch (System.Text.Json.JsonException) { throw new SpeechException("speech service sent something that is not a transcript"); }
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class Session : ISpeechSession
    {
        private readonly ChunkSpeech _e;
        private readonly List<short> _all = new();
        private readonly List<string> _settled = new();
        private int _pieceStart, _lastSentEnd;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private string _latest = "";
        public event Action<string>? Partial;

        public Session(ChunkSpeech e) { _e = e; _loop = Task.Run(Loop); }

        public void Push(ReadOnlySpan<short> samples) { lock (_all) _all.AddRange(samples.ToArray()); }

        private (short[] Piece, int End) Snapshot()
        {
            lock (_all) return (_all.GetRange(_pieceStart, _all.Count - _pieceStart).ToArray(), _all.Count);
        }

        /// <summary>The words on screen, refreshed while talking; long talking is settled piece by piece.</summary>
        private async Task Loop()
        {
            var interval = TimeSpan.FromMilliseconds(Math.Max(200, _e._o.ChunkIntervalMs));
            var piece = Pcm.Samples(_e.PieceSeconds * 1000);
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await Task.Delay(interval, _stop.Token).ConfigureAwait(false);
                    var (samples, end) = Snapshot();
                    // A real pause after a good stretch: settle up to it now, so letting go only waits for what came after.
                    var pause = samples.Length > Pcm.Samples(_e.SettleAtPauseSeconds * 1000)
                        ? Pcm.LastPause(samples, Pcm.Samples(2000), samples.Length - Pcm.Samples(300), quiet: Dictation.SilenceRms)
                        : -1;
                    if (pause > 0 && _e._gate.TryTake())
                    {
                        var settled = await _e.PostAsync(samples.AsMemory(0, pause), _stop.Token).ConfigureAwait(false);
                        lock (_all) { _settled.Add(settled); _pieceStart += pause; _latest = ""; _lastSentEnd = 0; }
                        Show();
                        continue;
                    }
                    if (samples.Length > piece)
                    {
                        // Settle the piece at a pause; the rest starts the next one. This one must be sent.
                        var cut = Pcm.QuietestPoint(samples, piece * 3 / 4, piece);
                        await _e._gate.TakeAsync(_stop.Token).ConfigureAwait(false);
                        var text = await _e.PostAsync(samples.AsMemory(0, cut), _stop.Token).ConfigureAwait(false);
                        lock (_all) { _settled.Add(text); _pieceStart += cut; _latest = ""; }
                        Show();
                        continue;
                    }
                    if (end - _lastSentEnd < Pcm.Samples(300) || samples.Length < Pcm.Samples(300)) continue; // nothing new worth asking about
                    if (!_e._gate.TryTake(Reserve)) continue; // keep requests for the final text
                    _lastSentEnd = end;
                    try
                    {
                        var text = await _e.PostAsync(samples, _stop.Token).ConfigureAwait(false);
                        lock (_all) _latest = text.TrimEnd('.', ' '); // a cut-off clip ends in a full stop nobody said
                        Show();
                    }
                    catch (SpeechException) { /* an update missed: the final text is what counts */ }
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Show()
        {
            string now;
            lock (_all) now = Words.Join(_settled.Append(_latest));
            Partial?.Invoke(now);
        }

        public async Task<string> FinishAsync(CancellationToken ct)
        {
            _stop.Cancel();
            try { await _loop.ConfigureAwait(false); } catch (SpeechException) { }
            var (rest, _) = Snapshot();
            var text = rest.Length >= Pcm.Samples(200) ? await _e.TranscribeAsync(rest, ct).ConfigureAwait(false) : "";
            lock (_all) return Words.Join(_settled.Append(text));
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
