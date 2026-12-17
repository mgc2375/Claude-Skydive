using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Mcp;

public sealed class DaemonUnavailableException : Exception
{
    public DaemonUnavailableException(string message) : base(message) { }
}

public sealed class DaemonException : Exception
{
    public string Code { get; }
    public DaemonException(string code, string message) : base(message) => Code = code;
}

/// <summary>
/// One connection to the daemon, holding this agent's cursor. Requests are sent one at a time.
/// If the daemon restarts, the next call reconnects and acquires a new cursor (and says so).
/// </summary>
public sealed class DaemonClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _name;
    private readonly string? _color;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private DaemonInfo? _info;
    private long _nextId;

    public DaemonClient(string name, string? color)
    {
        _name = name;
        _color = color;
    }

    public CursorInfo? Cursor { get; private set; }
    /// <summary>This agent's name: its cursor label, and the brain name its jobs are filed under.</summary>
    public string Name => _name;
    public HelloResult? Hello { get; private set; }
    /// <summary>Set when the connection had to be re-established; read once and cleared.</summary>
    public string? Notice { get; set; }

    public async Task<T> CallAsync<T>(string method, object? parameters, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureConnectedAsync(ct);
            try
            {
                // A cursor is taken only by agents that drive one; brains that post jobs need none.
                if (method == Methods.Gesture && Cursor is null) await AcquireAsync(ct);
                return await SendAsync<T>(method, parameters, ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException)
            {
                // The daemon went away mid-session: reconnect once, with a new cursor.
                var hadCursor = Cursor is not null;
                Drop();
                await EnsureConnectedAsync(ct);
                if (hadCursor || method == Methods.Gesture) await AcquireAsync(ct);
                Notice = "The claude-skydive daemon restarted" + (Cursor is null ? "" : $"; this agent now has cursor {Cursor.Id}") + ". Look again before acting.";
                return await SendAsync<T>(method, parameters, ct);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_stream is not null) return;
        if (!File.Exists(DaemonInfo.FilePath))
            throw new DaemonUnavailableException("The claude-skydive daemon is not running. Start skydived.exe on this Windows session (see README).");
        _info = Json.Deserialize<DaemonInfo>(await File.ReadAllTextAsync(DaemonInfo.FilePath, ct));
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync("127.0.0.1", _info.Port, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            tcp.Dispose();
            throw new DaemonUnavailableException($"The claude-skydive daemon (pid {_info.Pid}) did not answer on port {_info.Port}. Is it still running?");
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
        Hello = await SendAsync<HelloResult>(Methods.Hello, null, ct);
    }

    private async Task AcquireAsync(CancellationToken ct) =>
        Cursor = await SendAsync<CursorInfo>(Methods.Acquire, new AcquireParams { Name = _name, Color = _color }, ct);

    private async Task<T> SendAsync<T>(string method, object? parameters, CancellationToken ct)
    {
        var request = new Request
        {
            Id = Interlocked.Increment(ref _nextId),
            Token = _info!.Token,
            Method = method,
            Params = parameters is null ? null : JsonSerializer.SerializeToNode(parameters, Json.Options) as JsonObject,
        };
        await Framing.WriteAsync(_stream!, Json.Serialize(request), ct);
        var text = await Framing.ReadAsync(_stream!, ct) ?? throw new EndOfStreamException("The daemon closed the connection.");
        var response = Json.Deserialize<Response>(text);
        if (response.Id != request.Id) throw new IOException($"Reply {response.Id} does not match request {request.Id}.");
        if (!response.Ok) throw new DaemonException(response.Error?.Code ?? ErrorCodes.Internal, response.Error?.Message ?? "unknown error");
        return response.Result is null ? default! : response.Result.Deserialize<T>(Json.Options)!;
    }

    private void Drop()
    {
        _stream?.Dispose();
        _tcp?.Dispose();
        _stream = null;
        _tcp = null;
        Cursor = null;
    }

    public ValueTask DisposeAsync()
    {
        Drop();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
