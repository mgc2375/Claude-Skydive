using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ClaudeSkydive;
using ClaudeSkydive.Mcp;

// One agent = one process = one cursor. Name it with CLAUDE_SKYDIVE_NAME (shown on screen next to the cursor).
var name = Environment.GetEnvironmentVariable("CLAUDE_SKYDIVE_NAME") is { Length: > 0 } n ? n : $"claude-{Environment.ProcessId}";
var color = Environment.GetEnvironmentVariable("CLAUDE_SKYDIVE_COLOR");

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(new DaemonClient(name, color));
builder.Services.AddSingleton(sp => new CursorSession(sp.GetRequiredService<DaemonClient>()));
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "claude-skydive", Version = "0.1.0" };
        o.ServerInstructions = ServerText.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(CursorTools).Assembly, Json.Options);

await builder.Build().RunAsync();

internal static class ServerText
{
    public const string Instructions = """
        claude-skydive lets you work a Windows desktop live, with the seeing and thinking separate from the doing.

        You are a BRAIN: you look and you judge. Hands (several mice) do the clicking, in parallel, and a fast
        decision model on the PC turns each of your judgments into the right action.

        Work like this:
        1. look: see what happened since your last look (screen + sharp close-ups of what changed + events +
           your jobs' results). Pass until: [...] to wait for something (a dialog, the screen settling)
           instead of guessing delays. Coordinates are pixel positions in the TOP part of the latest look.
        2. post_jobs: for each thing that should happen, post a job: your judgment in plain words, and the
           candidate actions (each a list of steps). The decision model picks one, or none if your judgment
           does not call for any, and a free hand does it. post_jobs returns at once: keep looking and
           thinking while hands work. Use after for order, lane for things in the same window, expect to
           have the result checked, destructive for anything that deletes, overwrites or sends.
        3. look again: finished jobs, and NEEDS YOU for jobs the decision model was unsure about. When nothing on screen
           changed, a look is text only (no image tokens): it is cheap to look often.

        To go fast, spend as few of your own turns as possible:
        - Anything with more than one screen change is a PLAYBOOK, not several jobs: do, wait for what should happen,
          when/else to branch on what does happen, choose to let the decision model pick a branch, end "ask" for
          anything unexpected. It runs at the speed of the screen with no turn of yours in between.
        - Pre-post what you expect next with when: the job fires the instant its situation appears (a dialog, a value).
        - Post many jobs at once; independent ones run in parallel on different hands. Use lane per window.
        - Several brains can work at once (each looks and posts its own jobs; each look reports only your jobs).
        - Aim at what is shown, not at pixels, when you can: target_text / target_image on steps, seen / gone in
          conditions. The PC reads the screen itself when the step runs, so it works even if things moved.
          remember_image marks an icon once; read_text gets words and numbers back as text instead of an image.
        - Most apps also describe their own controls (the accessibility layer): ui_tree / ui_find give exact names,
          values and states as text, with no image. A step with action ui (or ui_do) presses, ticks, picks, opens or
          sets a control through the app itself: no pointer, no focus, no waiting for other hands, so dozens can
          run at once. Any step can aim at a control with element instead of x/y or text. Where an app does not
          describe a control (canvases, drawing views), use the mice as usual. Wait on a control's state with a
          control condition (enabled, value_equals, toggled, present: false), and fill a whole form in one step
          with parallel: true on an option of ui steps; windows that refuse direct input
          fall back to the accessibility layer automatically.
        - Playbooks recover from surprises on their own (a warning to accept, a dialog to dismiss, a retry);
          you only see the ones the decision model was unsure about.
        - When a playbook works and you will need it again, give the option save_as (with {{placeholders}} for
          values that change); next time use routine + args. Check routines before writing a new playbook.

        With the NVIDIA layer on (nvidia.json: a key and share_screen), screen changes arrive as digest events in
        words, and a look skips the image when they already say what changed: read them first and ask for the image
        (image: always) only when you need to see it. Steps can aim at something described in words (target_looks:
        "the door tag nearest grid C4"), and a looks condition waits for a statement to be true ("the door shows FD30S").

        Big work, several brains: as the lead, team_plan splits it into areas (levels, disciplines, windows, lists,
        parts of the screen) and writes a brief per helper; start one helper agent per brief, in parallel. Helpers
        pass their brain name on every call, team_claim an area, look with area (only their part), post jobs,
        and team_done. No brain's job can touch an area another brain has: leave a team_note instead. The hands
        are shared fairly between brains; give urgent jobs a higher priority. Notes for you appear in each look.

        Rules: the keyboard and focused window are shared, so every typing step belongs in the same option as
        the click that focuses the field. Touching the real mouse pauses everything; Ctrl+Alt+Shift+X stops all.
        The cursor_* tools still let you drive one cursor directly when you need to.
        """;
}
