namespace ClaudeSkydive.Gestures;

/// <summary>
/// Keeps hands steady between frames. The tracker drops a hand for a frame or two when it blurs or turns,
/// and now and then sees one that is not there; either way a held button let go, or something was pressed
/// that nobody meant. A new hand counts only after <see cref="Confirm"/> frames in a row, and a hand that
/// vanishes is held where it was for <see cref="Coast"/> before it is lost (which lets go of any button).
/// </summary>
public sealed class HandKeeper
{
    public int Confirm { get; init; } = 3;
    public TimeSpan Coast { get; init; } = TimeSpan.FromMilliseconds(150);

    private sealed class Kept { public required Hand Hand; public int Seen; public DateTime At; }
    private readonly List<Kept> _kept = new();

    public void Reset() => _kept.Clear();

    /// <summary>This frame's hands in, the hands to act on out. A hand keeps its place in the list while it lasts.</summary>
    public IReadOnlyList<Hand> Next(IReadOnlyList<Hand> hands, DateTime now, int max = 2)
    {
        var free = hands.ToList();
        foreach (var k in _kept)
        {
            // The same hand: the nearest one within two palm lengths of where it was.
            var near = free.OrderBy(h => Distance(h, k.Hand)).FirstOrDefault();
            if (near is null || Distance(near, k.Hand) > 2 * Palm(k.Hand)) continue;
            free.Remove(near);
            k.Hand = near; k.At = now; k.Seen++;
        }
        _kept.RemoveAll(k => k.At != now && (k.Seen < Confirm || now - k.At > Coast));
        _kept.AddRange(free.Select(h => new Kept { Hand = h, Seen = 1, At = now }));
        return _kept.Where(k => k.Seen >= Confirm).Take(max).Select(k => k.At == now ? k.Hand : k.Hand with { At = now }).ToList();
    }

    private static double Palm(Hand h) => Between(h.Points[Hand.Wrist], h.Points[Hand.MiddleMcp]);
    private static double Distance(Hand a, Hand b) => Between(a.Points[Hand.MiddleMcp], b.Points[Hand.MiddleMcp]);
    private static double Between(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
