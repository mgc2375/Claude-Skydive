namespace MultiCursor.Mcp;

/// <summary>
/// What this agent last saw. Coordinates the agent gives are positions in its latest screenshot;
/// they are turned into screen pixels with that screenshot's mapping, never guessed.
/// </summary>
public sealed class CursorSession
{
    public CursorSession(DaemonClient daemon) => Daemon = daemon;

    public DaemonClient Daemon { get; }
    public ScreenMapping? Mapping { get; set; }
    public int? Monitor { get; set; }
    /// <summary>Screenshot encoding: jpeg (fast, default) or png.</summary>
    public string Format { get; set; } = "jpeg";

    public PointPx ToScreen(double x, double y)
    {
        if (Mapping is null)
            throw new DaemonException(ErrorCodes.BadRequest, "Take a screenshot first: coordinates are positions in your latest screenshot.");
        try { return Mapping.ToScreen(x, y); }
        catch (ArgumentOutOfRangeException ex) { throw new DaemonException(ErrorCodes.BadRequest, ex.Message.Split(" (Parameter")[0]); }
    }
}
