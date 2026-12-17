namespace ClaudeSkydive.Mcp;

/// <summary>
/// What this agent last saw. Coordinates the agent gives are positions in its latest screenshot;
/// they are turned into screen pixels with that screenshot's mapping, never guessed.
/// </summary>
public sealed class CursorSession
{
    public CursorSession(DaemonClient daemon) => Daemon = daemon;

    private CursorSession(DaemonClient daemon, string brain, CursorSession parent)
    {
        Daemon = daemon;
        _brain = brain;
        Format = parent.Format;
    }

    private readonly string? _brain;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CursorSession> _brains = new(StringComparer.OrdinalIgnoreCase);

    public DaemonClient Daemon { get; }

    /// <summary>Who this is on the team board: the MCP client's own name, or a helper agent's.</summary>
    public string BrainName => _brain ?? Daemon.Name;

    /// <summary>
    /// The view of one brain. Helper agents started inside one Claude session share its connection;
    /// each passes its own brain name and gets its own latest look (and so its own coordinates).
    /// </summary>
    public CursorSession ForBrain(string? brain)
    {
        if (string.IsNullOrWhiteSpace(brain) || _brain is not null || brain.Trim().Equals(Daemon.Name, StringComparison.OrdinalIgnoreCase)) return this;
        return _brains.GetOrAdd(brain.Trim(), b => new CursorSession(Daemon, b, this));
    }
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
