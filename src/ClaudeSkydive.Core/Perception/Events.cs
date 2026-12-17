namespace ClaudeSkydive.Perception;

/// <summary>What a UI Automation event was about.</summary>
public sealed record UiInfo(string? Name, string? ControlType, string? AutomationId, string? Window, RectPx? Bounds, string? Value);

/// <summary>
/// One entry in the live event log. Kinds: screen (pixels changed), the UiKinds values, reflex (a reflex
/// fired), action (a cursor acted), human (a person used the mouse or keyboard), note, digest, pointing,
/// said (the person spoke an instruction to Claude).
/// </summary>
public sealed record PerceptionEvent(long Seq, DateTime At, string Kind, string Text, IReadOnlyList<RectPx>? Regions = null,
    UiInfo? Ui = null, int? Cursor = null)
{
    public const string Screen = "screen", Reflex = "reflex", Action = "action", Human = "human", Note = "note", Digest = "digest", Pointing = "pointing", Said = "said";
}

/// <summary>A small downscaled frame of the whole virtual screen, kept in memory for change tracking and key frames.</summary>
public sealed class Frame
{
    public Frame(long seq, DateTime at, int width, int height, byte[] bgr, RectPx source)
    {
        if (bgr.Length != width * height * 3) throw new ArgumentException("bgr must be width * height * 3 bytes.");
        Seq = seq; At = at; Width = width; Height = height; Bgr = bgr; Source = source;
    }
    public long Seq { get; }
    public DateTime At { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>24-bit BGR, rows top to bottom, no padding.</summary>
    public byte[] Bgr { get; }
    /// <summary>The screen area the frame covers.</summary>
    public RectPx Source { get; }
    public double ScaleX => (double)Source.Width / Width;
    public double ScaleY => (double)Source.Height / Height;
}
