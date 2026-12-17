namespace ClaudeSkydive.Holo;

/// <summary>The numbers docs/holo.md fixes.</summary>
public static class HoloLimits
{
    /// <summary>No message may be bigger than this, serialized as UTF-8 (the link caps frames at 64 KB).</summary>
    public const int MaxMessageBytes = 48 * 1024;

    /// <summary>A piece has at most this many vertices (uint16 indices, one message per piece).</summary>
    public const int MaxPieceVertices = 1500;

    /// <summary>A piece has at most this many triangles.</summary>
    public const int MaxPieceTriangles = 1500;

    /// <summary>Revit's internal unit is the foot.</summary>
    public const double FeetToMetres = 0.3048;

    /// <summary>The add-in's preferred loopback port.</summary>
    public const int DefaultPort = 7316;

    /// <summary>Used when a <c>holo</c> message gives no <c>max_tris</c>.</summary>
    public const int DefaultMaxTriangles = 2_000_000;

    /// <summary>The auth line is short; anything longer than this before auth ends the connection.</summary>
    public const int MaxAuthLineBytes = 1024;

    /// <summary>Longest line read from the client after auth.</summary>
    public const int MaxLineBytes = 64 * 1024;

    /// <summary>Names in <c>holo-meta</c> and <c>holo-error</c> are cut to this many characters.</summary>
    public const int MaxTextLength = 512;
}
