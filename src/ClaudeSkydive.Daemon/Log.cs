namespace ClaudeSkydive.Daemon;

internal static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(DaemonInfo.Directory, "daemon.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DaemonInfo.Directory);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 5_000_000) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break input */ }
    }
}
