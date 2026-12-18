namespace ClaudeSkydive.Voice;

/// <summary>
/// Live when it can be reached, the short uploads when not - decided when you start talking, and again if
/// live breaks part way (everything said so far is handed to the fallback, so nothing is lost). After live
/// fails, the fallback is used straight away for a while before live is tried again.
/// </summary>
public sealed class AutoSpeech : ISpeechEngine, IDisposable
{
    private readonly ISpeechEngine _live, _fallback;
    private readonly Func<DateTime> _now;
    private DateTime _retryLiveAt = DateTime.MinValue;
    public static readonly TimeSpan RetryLiveAfter = TimeSpan.FromMinutes(5);
    public string Name => "auto";
    /// <summary>Which engine the last session started on, and why when it is the fallback.</summary>
    public string Using { get; private set; } = "";
    public event Action<string>? Said;

    public AutoSpeech(ISpeechEngine live, ISpeechEngine fallback, Func<DateTime>? now = null)
    {
        _live = live; _fallback = fallback; _now = now ?? (() => DateTime.UtcNow);
    }

    public async Task<ISpeechSession> StartAsync(CancellationToken ct)
    {
        if (_now() >= _retryLiveAt)
        {
            try
            {
                var s = await _live.StartAsync(ct).ConfigureAwait(false);
                if (Using != _live.Name) Said?.Invoke($"speech: {_live.Name}");
                Using = _live.Name;
                return new Guarded(this, s);
            }
            catch (SpeechException ex) { LiveFailed(ex.Message); }
        }
        Using = _fallback.Name;
        return await _fallback.StartAsync(ct).ConfigureAwait(false);
    }

    private void LiveFailed(string why)
    {
        _retryLiveAt = _now() + RetryLiveAfter;
        Said?.Invoke($"speech: {why}; using {_fallback.Name} (live is tried again in {RetryLiveAfter.TotalMinutes:0} min)");
    }

    public Task<string> TranscribeAsync(short[] samples, CancellationToken ct) => _fallback.TranscribeAsync(samples, ct);

    public void Dispose()
    {
        (_live as IDisposable)?.Dispose();
        (_fallback as IDisposable)?.Dispose();
    }

    /// <summary>A live session with a copy of its audio, ready to move to the fallback.</summary>
    private sealed class Guarded : ISpeechSession
    {
        private readonly AutoSpeech _a;
        private ISpeechSession _s;
        private readonly List<short> _copy = new();
        private bool _movedToFallback;
        public event Action<string>? Partial;

        public Guarded(AutoSpeech a, ISpeechSession s)
        {
            _a = a; _s = s;
            _s.Partial += Forward;
        }

        private void Forward(string t) => Partial?.Invoke(t);

        public void Push(ReadOnlySpan<short> samples)
        {
            lock (_copy) _copy.AddRange(samples.ToArray());
            _s.Push(samples);
        }

        public async Task<string> FinishAsync(CancellationToken ct)
        {
            try { return await _s.FinishAsync(ct).ConfigureAwait(false); }
            catch (SpeechException ex) when (!_movedToFallback)
            {
                _movedToFallback = true;
                _a.LiveFailed(ex.Message);
                short[] all;
                lock (_copy) all = _copy.ToArray();
                return await _a._fallback.TranscribeAsync(all, ct).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() => _s.DisposeAsync();
    }
}
