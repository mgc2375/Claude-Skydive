using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Mac;

/// <summary>
/// --app: this process was started by the glasses app and lives exactly as long as it. The app holds our
/// stdin; when it quits, crashes or lets go, stdin ends and we stop (releasing anything held).
/// </summary>
internal static class AppLink
{
    public static void Read(Action<JsonObject> command, Action gone)
    {
        new Thread(() =>
        {
            while (Console.In.ReadLine() is { } line)
            {
                try { if (JsonNode.Parse(line) is JsonObject o) command(o); }
                catch (JsonException) { /* not for us */ }
            }
            gone();
            Thread.Sleep(5000); // a clean stop takes far less; never outlive the app
            Environment.Exit(0);
        }) { IsBackground = true, Name = "app link" }.Start();
    }
}
