using System.Text.Json.Serialization;

namespace ClaudeSkydive.Sight;

/// <summary>A piece of the screen at full resolution: 24-bit BGR, rows top to bottom.</summary>
public sealed record ScreenImage(RectPx Region, byte[] Bgr)
{
    public int Width => Region.Width;
    public int Height => Region.Height;
}

/// <summary>Grabs any part of the screen at full resolution (Windows: GDI).</summary>
public interface IScreenReader
{
    ScreenImage Capture(RectPx region);
}

/// <summary>A line or word of text found on screen.</summary>
public sealed record TextHit(string Text, RectPx Bounds);

/// <summary>Reads text in a part of the screen (Windows: the built-in OCR engine).</summary>
public interface ITextReader
{
    Task<IReadOnlyList<TextHit>> ReadAsync(ScreenImage image, CancellationToken ct);
}

/// <summary>
/// What to find on screen, instead of a fixed point: text (read locally), or a remembered image
/// (an icon, a button, anything a brain marked once). Optionally only inside a region, and the
/// n-th match counting left to right, top to bottom.
/// </summary>
public sealed class Target
{
    /// <summary>Text to find (case-insensitive; a whole word or phrase on one line).</summary>
    public string? Text { get; set; }
    /// <summary>The name of an image remembered with templates.remember.</summary>
    public string? Image { get; set; }
    /// <summary>A control found through the app's accessibility layer (name, role, automation id): exact bounds, no reading.</summary>
    public Access.UiQuery? Element { get; set; }
    /// <summary>Something described in words ("the door tag nearest grid C4"), found by NVIDIA's locate model.</summary>
    public string? Looks { get; set; }
    /// <summary>[x, y, width, height] in screen pixels to look in; omitted = the primary monitor.</summary>
    public int[]? Region { get; set; }
    /// <summary>Which match, 1 = first.</summary>
    public int Occurrence { get; set; } = 1;
    /// <summary>Offset from the match's centre, in screen pixels (to click next to a label, say).</summary>
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }

    [JsonIgnore]
    public string Describe =>
        (Text is not null ? $"text '{Text}'" : Image is not null ? $"image '{Image}'" : Looks is not null ? $"'{Looks}'" : Element?.Describe ?? "nothing") + (Occurrence > 1 ? $" #{Occurrence}" : "") +
        (Region is { Length: 4 } r ? $" in [{r[0]}, {r[1]}, {r[2]} x {r[3]}]" : "");
}

/// <summary>Where a target was found.</summary>
public sealed record TargetHit(RectPx Bounds, string What, double Score)
{
    public PointPx Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);
}
