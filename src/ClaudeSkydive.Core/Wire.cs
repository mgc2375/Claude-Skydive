using System.Text.Json.Nodes;

namespace ClaudeSkydive;

/// <summary>Client to daemon. One connection = one client = at most one cursor.</summary>
public sealed class Request
{
    public long Id { get; set; }
    public string Token { get; set; } = "";
    public string Method { get; set; } = "";
    public JsonObject? Params { get; set; }
}

public sealed class Response
{
    public long Id { get; set; }
    public bool Ok { get; set; }
    public JsonNode? Result { get; set; }
    public ErrorInfo? Error { get; set; }

    public static Response Success(long id, object? result) =>
        new() { Id = id, Ok = true, Result = result is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(result, Json.Options) };

    public static Response Failure(long id, string code, string message) =>
        new() { Id = id, Ok = false, Error = new ErrorInfo { Code = code, Message = message } };
}

public sealed class ErrorInfo
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public static class ErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string UnknownMethod = "unknown_method";
    public const string BadRequest = "bad_request";
    public const string NoCursor = "no_cursor";
    public const string Busy = "busy";
    public const string Paused = "paused";
    public const string Failed = "gesture_failed";
    public const string Internal = "internal_error";
}

public static class Methods
{
    public const string Hello = "hello";
    public const string Acquire = "acquire";
    public const string ReleaseCursor = "release_cursor";
    public const string List = "list";
    public const string Gesture = "gesture";
    public const string Screenshot = "screenshot";
}

/// <summary>Written by the daemon so clients can find it. Holds a per-run secret, so it lives in the user's profile.</summary>
public sealed class DaemonInfo
{
    public int Pid { get; set; }
    public int Port { get; set; }
    public string Token { get; set; } = "";
    public string Backend { get; set; } = "";
    public int MaxCursors { get; set; }
    public DateTimeOffset StartedAt { get; set; }

    public static string Directory =>
        Environment.GetEnvironmentVariable("CLAUDE_SKYDIVE_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeSkydive");

    public static string FilePath => Path.Combine(Directory, "daemon.json");
}

public sealed class HelloResult
{
    public string Version { get; set; } = "";
    public string Backend { get; set; } = "";
    public bool DevicePerCursor { get; set; }
    public int MaxCursors { get; set; }
    public string? Paused { get; set; }
}

public sealed class AcquireParams
{
    public string Name { get; set; } = "";
    public string? Color { get; set; }
}

public sealed class GestureParams
{
    public Gesture Gesture { get; set; } = null!;
}

public sealed class ScreenshotParams
{
    /// <summary>0 = primary monitor, 1.. = the others. Omitted with no region = primary.</summary>
    public int? Monitor { get; set; }
    /// <summary>[x, y, width, height] in screen pixels; overrides monitor.</summary>
    public int[]? Region { get; set; }
    public int MaxWidth { get; set; } = 1280;
    public int MaxHeight { get; set; } = 800;
    /// <summary>"jpeg" (default: several times faster to encode and send) or "png" (lossless, for reading tiny text).</summary>
    public string Format { get; set; } = "jpeg";
    /// <summary>JPEG quality, 50-100.</summary>
    public int Quality { get; set; } = 90;
}

public sealed class ScreenshotResult
{
    public string ImageBase64 { get; set; } = "";
    public string MimeType { get; set; } = "image/jpeg";
    public long CaptureMs { get; set; }
    public ScreenMapping Mapping { get; set; } = null!;
    public List<RectPx> Monitors { get; set; } = new();
    public List<CursorInfo> Cursors { get; set; } = new();
    public string? Paused { get; set; }
}
