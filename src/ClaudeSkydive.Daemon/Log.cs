namespace ClaudeSkydive.Daemon;

internal static class Log
{
    public static string FilePath => Host.Log.FilePath;
    public static void Info(string message) => Host.Log.Info(message);
    public static void Error(string message) => Host.Log.Error(message);
}
