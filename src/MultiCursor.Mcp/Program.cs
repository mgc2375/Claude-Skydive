using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MultiCursor;
using MultiCursor.Mcp;

// One agent = one process = one cursor. Name it with MULTI_CURSOR_NAME (shown on screen next to the cursor).
var name = Environment.GetEnvironmentVariable("MULTI_CURSOR_NAME") is { Length: > 0 } n ? n : $"claude-{Environment.ProcessId}";
var color = Environment.GetEnvironmentVariable("MULTI_CURSOR_COLOR");

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(new DaemonClient(name, color));
builder.Services.AddSingleton(sp => new CursorSession(sp.GetRequiredService<DaemonClient>()));
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "multi-cursor", Version = "0.1.0" };
        o.ServerInstructions = ServerText.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(CursorTools).Assembly, Json.Options);

await builder.Build().RunAsync();

internal static class ServerText
{
    public const string Instructions = """
        multi-cursor gives you your own mouse cursor on a Windows desktop that other agents are using at the same time.
        Your cursor is drawn on screen as a coloured arrow with your name; theirs are drawn too.

        How to work:
        1. cursor_screenshot first. All coordinates are pixel positions in your latest screenshot.
        2. Act. Each action runs as one uninterrupted unit: other agents' clicks never land in the middle of yours.
        3. Look before and after every action that matters. Other agents change the screen between your screenshots.

        For speed (every tool call costs a round trip):
        - When you know the next several steps, do them in ONE cursor_sequence call (click, type, keys, wait, drag...),
          which also returns a screenshot at the end.
        - Otherwise pass screenshot_after: true instead of calling cursor_screenshot separately.
        - Use cursor_zoom only when you cannot read something; screenshots are JPEG unless you ask for png.

        Rules of the shared desktop:
        - The keyboard and the focused window are shared. Always give focus_x/focus_y to cursor_type and cursor_keys
          when the target is a field, so the click and the typing happen together.
        - Holding a button (cursor_press) blocks every other agent. Prefer cursor_drag. Release quickly.
        - If a person touches the mouse or keyboard, everyone waits; if the person pauses agents, actions wait and
          eventually fail with "paused". Do not retry in a loop: report it.
        - If the pointer does not land where asked, nothing is pressed and you get an error. Take a new screenshot.
        """;
}
