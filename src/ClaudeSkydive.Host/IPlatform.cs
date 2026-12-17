using ClaudeSkydive.Board;
using ClaudeSkydive.Direct;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Host;

/// <summary>What one operating system gives the live pipeline. Anything it cannot do, it says why.</summary>
public interface IPlatform
{
    /// <summary>"Windows", "macOS".</summary>
    string Name { get; }
    /// <summary>Every monitor in screen units (Windows: physical pixels; macOS: points), primary first.</summary>
    List<RectPx> Monitors();
    /// <summary>A small copy of the whole desktop for the eyes, at most maxWidth wide; null if the screen cannot be read now.</summary>
    Frame? GrabFrame(long seq, int maxWidth);
    /// <summary>Draw a clip plan from the live screen: the base view and every close-up with its caption.</summary>
    ClipImage Render(ClipPlan plan, string format, int quality);
    /// <summary>Full-resolution reads of parts of the screen (text reading, image matching).</summary>
    IScreenReader Screen { get; }
    ITextReader? CreateTextReader(out string why);
    /// <summary>Start reporting UI events (windows, menus, focus, values); null when the platform cannot.</summary>
    IDisposable? WatchUi(Action<string, UiInfo> sink, out string why);
    /// <summary>How hands reach apps without the shared cursor; null when unavailable. The platform disposes it.</summary>
    IDirectRoute? CreateDirect(out string why);
    /// <summary>Encode a BGR image (rows top to bottom) as PNG or JPEG, for the NVIDIA layer.</summary>
    byte[] Encode(byte[] bgr, int width, int height, bool png, int quality);
    /// <summary>One line for the state file: what the accessibility layer is here.</summary>
    string AccessibilityName { get; }
}
