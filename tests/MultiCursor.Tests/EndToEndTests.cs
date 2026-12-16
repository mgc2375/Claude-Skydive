using System.Net.Sockets;
using ModelContextProtocol.Protocol;
using MultiCursor.Mcp;

namespace MultiCursor.Tests;

/// <summary>
/// The real daemon server and the real MCP-side client and tools, over loopback, with a fake
/// input backend and a fake screen (3840 x 2160, shown to agents at 1280 x 720).
/// </summary>
[Collection("daemon")]
public sealed class EndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mc-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeBackend _backend = new() { MaxCursors = 3 };
    private readonly Arbiter _arbiter;
    private readonly DaemonServer _server;
    private static readonly RectPx Screen = new(0, 0, 3840, 2160);

    public EndToEndTests()
    {
        Environment.SetEnvironmentVariable("MULTI_CURSOR_DIR", _dir);
        _arbiter = new Arbiter(_backend, new ArbiterOptions { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0, DragStepMs = 0 });
        _server = new DaemonServer(_arbiter,
            (region, w, h) => new Shot(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, ScreenMapping.Fit(region, w, h)),
            () => new List<RectPx> { Screen });
        _server.Start();
    }

    private static CursorSession Agent(string name) => new(new DaemonClient(name, null));

    private static string TextOf(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [Fact]
    public async Task Two_agents_get_their_own_cursors_and_image_coordinates_map_to_exact_screen_pixels()
    {
        var a = Agent("alpha");
        var b = Agent("beta");

        var shot = await CursorTools.Screenshot(a);
        Assert.NotEqual(true, shot.IsError);
        Assert.Contains(shot.Content, c => c is ImageContentBlock);
        Assert.Contains("1280 x 720", TextOf(shot));
        await CursorTools.Screenshot(b);

        // Image (100, 50) at scale 3 is screen (301, 151): the centre of the 3x3 block it covers.
        var r1 = await CursorTools.Click(a, 100, 50);
        Assert.NotEqual(true, r1.IsError);
        var r2 = await CursorTools.Click(b, 200, 60, button: "right");
        Assert.NotEqual(true, r2.IsError);

        var events = _backend.Events.ToList();
        Assert.Contains("1:move 301,151", events);
        Assert.Contains("2:move 601,181", events);
        Assert.Contains("2:down Right", events);

        var status = TextOf(await CursorTools.Status(a));
        Assert.Contains("YOU: 'alpha'", status);
        Assert.Contains("other: 'beta'", status);
        Assert.Contains("at (100, 50)", status);
    }

    [Fact]
    public async Task Actions_need_a_screenshot_and_points_inside_it()
    {
        var a = Agent("alpha");
        var before = await CursorTools.Click(a, 10, 10);
        Assert.True(before.IsError);
        Assert.Contains("screenshot first", TextOf(before));

        await CursorTools.Screenshot(a);
        var outside = await CursorTools.Click(a, 1280, 10);
        Assert.True(outside.IsError);
        Assert.Empty(_backend.Events);
    }

    [Fact]
    public async Task Typing_focuses_and_types_as_one_action()
    {
        var a = Agent("alpha");
        await CursorTools.Screenshot(a);
        var r = await CursorTools.Type(a, "FD30S", focus_x: 10, focus_y: 20);
        Assert.NotEqual(true, r.IsError);
        Assert.Equal(new[] { "1:move 31,61", "1:down Left", "1:up Left", "text FD30S" }, _backend.Events);
    }

    [Fact]
    public async Task A_disconnected_agent_lets_go_of_its_buttons_and_its_cursor()
    {
        var a = Agent("alpha");
        var b = Agent("beta");
        await CursorTools.Screenshot(a);
        await CursorTools.Screenshot(b);
        await CursorTools.Press(a, 10, 10);
        await a.Daemon.DisposeAsync();

        // b was blocked by a's held button; once a is gone b can act.
        var r = await CursorTools.Click(b, 50, 50);
        Assert.NotEqual(true, r.IsError);
        Assert.Contains("1:up Left", _backend.Events);
        Assert.Single(_arbiter.List());
    }

    [Fact]
    public async Task A_wrong_token_is_refused()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _server.Port);
        var stream = tcp.GetStream();
        await Framing.WriteAsync(stream, Json.Serialize(new Request { Id = 1, Token = "nope", Method = Methods.Acquire }));
        var reply = Json.Deserialize<Response>((await Framing.ReadAsync(stream))!);
        Assert.False(reply.Ok);
        Assert.Equal(ErrorCodes.Unauthorized, reply.Error!.Code);
        Assert.Empty(_arbiter.List());
    }

    [Fact]
    public async Task Without_the_daemon_tools_say_so()
    {
        _server.Dispose();
        var a = Agent("alpha");
        var r = await CursorTools.Screenshot(a);
        Assert.True(r.IsError);
        Assert.Contains("not running", TextOf(r));
    }

    public void Dispose()
    {
        _server.Dispose();
        _arbiter.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
