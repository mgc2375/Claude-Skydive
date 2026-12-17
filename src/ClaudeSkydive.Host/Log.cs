namespace ClaudeSkydive.Host;

/// <summary>The daemon's log file (daemon.log next to daemon.json); never throws.</summary>
public static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(DaemonInfo.Directory, "daemon.log");
    /// <summary>Also echo to the console (macOS daemon run from a terminal).</summary>
    public static bool Echo { get; set; }

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        try
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}";
            if (Echo) Console.Error.WriteLine(line);
            lock (Gate)
            {
                Directory.CreateDirectory(DaemonInfo.Directory);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 5_000_000) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch { /* logging must never break input */ }
    }
}
