using System.Text;

namespace ClaudeSkydive.Revit;

/// <summary>%LOCALAPPDATA%\ClaudeSkydive\revit.log. Never throws.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeSkydive");

    public static string FilePath => Path.Combine(Directory, "revit.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > 4 * 1024 * 1024)
                {
                    var old = FilePath + ".1";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(FilePath, old);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never take Revit down.
        }
    }

    public static void Error(string what, Exception ex) => Write($"ERROR {what}: {ex}");
}
