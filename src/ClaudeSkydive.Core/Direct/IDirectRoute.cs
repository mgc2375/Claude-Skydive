namespace ClaudeSkydive.Direct;

/// <summary>
/// A way for hands to reach apps without the one shared cursor. Windows: posted messages with a
/// per-hand context inside the app (DirectInput + mchook.dll). macOS: events sent to the app's own
/// process (PidInput). Throws NotDirectException when the target cannot take it, so the arbiter can
/// fall back.
/// </summary>
public interface IDirectRoute
{
    /// <summary>Turns text / image / control targets into points as each gesture runs (set by the arbiter).</summary>
    Func<Gesture, CancellationToken, Task<Gesture>>? Resolve { get; set; }
    bool Handles(Gesture g);
    Task RunAsync(int hand, Gesture g, bool concurrent, CancellationToken ct);
}
