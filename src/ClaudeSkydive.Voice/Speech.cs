namespace ClaudeSkydive.Voice;

public sealed class SpeechException : Exception
{
    public SpeechException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>One stretch of talking: audio in as it is recorded, the words so far out, the final text at the end.</summary>
public interface ISpeechSession : IAsyncDisposable
{
    /// <summary>16 kHz mono 16-bit samples, as recorded. Never blocks.</summary>
    void Push(ReadOnlySpan<short> samples);
    /// <summary>Everything heard so far (may still change), on a background thread.</summary>
    event Action<string>? Partial;
    /// <summary>No more audio: the final text of the whole stretch.</summary>
    Task<string> FinishAsync(CancellationToken ct);
}

/// <summary>A way of turning speech into text.</summary>
public interface ISpeechEngine
{
    /// <summary>"live" or "chunks", for the log.</summary>
    string Name { get; }
    /// <summary>A new session; throws SpeechException when the service cannot be reached.</summary>
    Task<ISpeechSession> StartAsync(CancellationToken ct);
    /// <summary>A whole recording at once (the fallback when a live session fails part way).</summary>
    Task<string> TranscribeAsync(short[] samples, CancellationToken ct);
}

/// <summary>At most N requests in any minute. Optional requests (on-screen updates) leave room for the final ones.</summary>
public sealed class RateGate
{
    private readonly int _perMinute;
    private readonly Queue<DateTime> _sent = new();
    private readonly Func<DateTime> _now;
    public RateGate(int perMinute, Func<DateTime>? now = null) { _perMinute = Math.Max(1, perMinute); _now = now ?? (() => DateTime.UtcNow); }

    private int CountLocked(DateTime now)
    {
        while (_sent.Count > 0 && now - _sent.Peek() >= TimeSpan.FromMinutes(1)) _sent.Dequeue();
        return _sent.Count;
    }

    /// <summary>Take a request now if one is free, keeping `reserve` back for what must be sent.</summary>
    public bool TryTake(int reserve = 0)
    {
        lock (_sent)
        {
            var now = _now();
            if (CountLocked(now) + reserve >= _perMinute) return false;
            _sent.Enqueue(now);
            return true;
        }
    }

    /// <summary>Wait for a request.</summary>
    public async Task TakeAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_sent)
            {
                var now = _now();
                if (CountLocked(now) < _perMinute) { _sent.Enqueue(now); return; }
                wait = TimeSpan.FromMinutes(1) - (now - _sent.Peek()) + TimeSpan.FromMilliseconds(10);
            }
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
    }

    public int Left { get { lock (_sent) return Math.Max(0, _perMinute - CountLocked(_now())); } }
}

internal static class Words
{
    /// <summary>Pieces of transcript joined with single spaces.</summary>
    public static string Join(IEnumerable<string> parts) =>
        string.Join(" ", parts.Select(p => p.Trim()).Where(p => p.Length > 0));
}
