namespace ClaudeSkydive.Voice;

/// <summary>
/// Live when it can be reached, the short uploads when not - decided when you start talking, and again if
/// live breaks part way (everything said so far is handed to the fallback, so nothing is lost). After live
/// fails, the fallback is used straight away for a while before live is tried again; but when the fallback
/// fails too, everything is played to a fresh live session before giving up.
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
                return new Guarded(this, s, live: true);
            }
            catch (SpeechException ex) { LiveFailed(ex.Message); }
        }
        Using = _fallback.Name;
        return new Guarded(this, await _fallback.StartAsync(ct).ConfigureAwait(false), live: false);
    }

    /// <summary>A whole stretch of talking through a fresh live session.</summary>
    private async Task<string> ReplayLive(short[] all, CancellationToken ct)
    {
        await using var s = await _live.StartAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < all.Length; i += Pcm.Samples(100)) s.Push(all.AsSpan(i, Math.Min(Pcm.Samples(100), all.Length - i)));
        return await s.FinishAsync(ct).ConfigureAwait(false);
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

    /// <summary>A session with a copy of its audio, ready to move to the other engine.</summary>
    private sealed class Guarded : ISpeechSession
    {
        private readonly AutoSpeech _a;
        private readonly ISpeechSession _s;
        private readonly bool _live;
        private readonly List<short> _copy = new();
        public event Action<string>? Partial;

        public Guarded(AutoSpeech a, ISpeechSession s, bool live)
        {
            _a = a; _s = s; _live = live;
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
            catch (SpeechException ex)
            {
                short[] all;
                lock (_copy) all = _copy.ToArray();
                if (_live)
                {
                    _a.LiveFailed(ex.Message);
                    try { return await _a._fallback.TranscribeAsync(all, ct).ConfigureAwait(false); }
                    catch (SpeechException again) { ex = again; }
                }
                _a.Said?.Invoke($"speech: {ex.Message}; trying live with all of it");
                try { return await _a.ReplayLive(all, ct).ConfigureAwait(false); }
                catch (SpeechException) { throw ex; } // the first reason says more
            }
        }

        public ValueTask DisposeAsync() => _s.DisposeAsync();
    }
}
