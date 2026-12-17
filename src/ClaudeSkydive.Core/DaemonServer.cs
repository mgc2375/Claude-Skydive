using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeSkydive.Board;

namespace ClaudeSkydive;

/// <summary>What to capture: a screen region, fitted inside max width/height, encoded as jpeg or png.</summary>
public sealed record CaptureRequest(RectPx Region, int MaxWidth, int MaxHeight, string Format, int Quality);

/// <summary>A captured image and how its pixels map to the screen.</summary>
public sealed record Shot(byte[] Data, string MimeType, ScreenMapping Mapping);

/// <summary>
/// Serves clients on 127.0.0.1 with a per-run secret. One connection holds at most one cursor,
/// and the cursor is released (buttons let go) when the connection closes, however it closes.
/// </summary>
public sealed class DaemonServer : IDisposable
{
    private readonly Arbiter _arbiter;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly Func<CaptureRequest, Shot> _capture;
    private readonly Func<List<RectPx>> _monitors;

    private readonly Action<string> _info;
    private readonly Action<string> _error;

    /// <summary>The live pipeline (eyes, job board, folder), when it is running.</summary>
    public LiveServices? Live { get; set; }

    public DaemonServer(Arbiter arbiter, Func<CaptureRequest, Shot> capture, Func<List<RectPx>> monitors,
        Action<string>? info = null, Action<string>? error = null)
    {
        _arbiter = arbiter;
        _capture = capture;
        _monitors = monitors;
        _info = info ?? (_ => { });
        _error = error ?? (_ => { });
    }

    /// <summary>
    /// Agents often look at the same screen at nearly the same moment. A capture asked for while an
    /// identical one is running, or finished within this window, is shared instead of repeated.
    /// </summary>
    public static readonly TimeSpan ShareWindow = TimeSpan.FromMilliseconds(40);
    private readonly object _captureLock = new();
    private readonly Dictionary<CaptureRequest, (DateTime Started, Task<Shot> Shot)> _captures = new();

    private Task<Shot> CaptureShared(CaptureRequest request)
    {
        lock (_captureLock)
        {
            var now = DateTime.UtcNow;
            if (_captures.TryGetValue(request, out var entry) && (!entry.Shot.IsCompleted || now - entry.Started < ShareWindow))
                return entry.Shot;
            foreach (var stale in _captures.Where(kv => kv.Value.Shot.IsCompleted && now - kv.Value.Started >= ShareWindow).Select(kv => kv.Key).ToList())
                _captures.Remove(stale);
            var task = Task.Run(() => _capture(request));
            _captures[request] = (now, task);
            return task;
        }
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Start()
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Directory.CreateDirectory(DaemonInfo.Directory);
        var info = new DaemonInfo
        {
            Pid = Environment.ProcessId, Port = port, Token = _token, Backend = _arbiter.Backend.Name,
            MaxCursors = _arbiter.Backend.MaxCursors, StartedAt = DateTimeOffset.Now,
        };
        var tmp = DaemonInfo.FilePath + ".tmp";
        File.WriteAllText(tmp, Json.Serialize(info));
        File.Move(tmp, DaemonInfo.FilePath, overwrite: true);
        _info($"Listening on 127.0.0.1:{port} with the {_arbiter.Backend.Name} backend ({_arbiter.Backend.MaxCursors} cursors).");
        _ = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _error($"accept: {ex.Message}"); continue; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        int? cursor = null;
        var look = new LookState();
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            while (!_cts.IsCancellationRequested)
            {
                var text = await Framing.ReadAsync(stream, _cts.Token);
                if (text is null) break;
                Response response;
                Request? request = null;
                try
                {
                    request = Json.Deserialize<Request>(text);
                    if (!TokenMatches(request.Token))
                    {
                        await Framing.WriteAsync(stream, Json.Serialize(Response.Failure(request.Id, ErrorCodes.Unauthorized, "Wrong token.")), _cts.Token);
                        break;
                    }
                    (response, cursor) = await Handle(request, cursor, look);
                }
                catch (GestureException ex) { response = Response.Failure(request?.Id ?? 0, ex.Code, ex.Message); }
                catch (JsonException ex) { response = Response.Failure(request?.Id ?? 0, ErrorCodes.BadRequest, ex.Message); }
                catch (Exception ex)
                {
                    _error($"{request?.Method}: {ex}");
                    response = Response.Failure(request?.Id ?? 0, ErrorCodes.Internal, ex.Message);
                }
                await Framing.WriteAsync(stream, Json.Serialize(response), _cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or EndOfStreamException or ObjectDisposedException)
        {
            // client went away
        }
        finally
        {
            if (cursor is { } id)
            {
                _arbiter.Release(id);
                _info($"cursor {id} released (client disconnected).");
            }
            client.Dispose();
        }
    }

    private async Task<(Response, int?)> Handle(Request r, int? cursor, LookState look)
    {
        T Params<T>() where T : new() => r.Params is null ? new T() : r.Params.Deserialize<T>(Json.Options) ?? new T();

        switch (r.Method)
        {
            case Methods.Hello:
                return (Response.Success(r.Id, new HelloResult
                {
                    Version = typeof(DaemonServer).Assembly.GetName().Version?.ToString() ?? "",
                    Backend = _arbiter.Backend.Name, DevicePerCursor = _arbiter.Backend.DevicePerCursor,
                    MaxCursors = _arbiter.Backend.MaxCursors, Paused = _arbiter.PauseReason,
                }), cursor);

            case Methods.Acquire:
            {
                if (cursor is not null) throw new GestureException(ErrorCodes.BadRequest, "This connection already has a cursor.");
                var p = Params<AcquireParams>();
                var info = _arbiter.Acquire(p.Name, p.Color);
                _info($"cursor {info.Id} acquired by '{info.Name}'.");
                return (Response.Success(r.Id, info), info.Id);
            }

            case Methods.ReleaseCursor:
                if (cursor is { } held) _arbiter.Release(held);
                return (Response.Success(r.Id, new { released = cursor }), null);

            case Methods.List:
                return (Response.Success(r.Id, new { cursors = _arbiter.List(), paused = _arbiter.PauseReason }), cursor);

            case Methods.Gesture:
            {
                if (cursor is not { } id) throw new GestureException(ErrorCodes.NoCursor, "Acquire a cursor first.");
                var p = r.Params?.Deserialize<GestureParams>(Json.Options) ?? throw new GestureException(ErrorCodes.BadRequest, "params.gesture is missing.");
                var result = await _arbiter.RunAsync(id, p.Gesture, _cts.Token);
                return (Response.Success(r.Id, result), cursor);
            }

            case Methods.Screenshot:
            {
                var p = Params<ScreenshotParams>();
                var monitors = _monitors();
                RectPx region;
                if (p.Region is { } rg)
                {
                    if (rg.Length != 4 || rg[2] <= 0 || rg[3] <= 0) throw new GestureException(ErrorCodes.BadRequest, "region is [x, y, width, height].");
                    region = new RectPx(rg[0], rg[1], rg[2], rg[3]);
                }
                else
                {
                    var index = p.Monitor ?? 0;
                    if (index < 0 || index >= monitors.Count)
                        throw new GestureException(ErrorCodes.BadRequest, $"monitor {index} does not exist; there are {monitors.Count}.");
                    region = monitors[index];
                }
                var format = p.Format?.ToLowerInvariant() switch
                {
                    null or "" or "jpeg" or "jpg" => "jpeg",
                    "png" => "png",
                    _ => throw new GestureException(ErrorCodes.BadRequest, "format is jpeg or png."),
                };
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var shot = await CaptureShared(new CaptureRequest(region, Math.Clamp(p.MaxWidth, 64, 4096), Math.Clamp(p.MaxHeight, 64, 4096),
                    format, format == "png" ? 0 : Math.Clamp(p.Quality, 50, 100)));
                return (Response.Success(r.Id, new ScreenshotResult
                {
                    ImageBase64 = Convert.ToBase64String(shot.Data), MimeType = shot.MimeType, CaptureMs = sw.ElapsedMilliseconds,
                    Mapping = shot.Mapping, Monitors = monitors,
                    Cursors = _arbiter.List().ToList(), Paused = _arbiter.PauseReason,
                }), cursor);
            }

            case var m when LiveApi.IsUi(m):
                return (Response.Success(r.Id, await LiveApi.HandleUi(Live?.Access ?? _arbiter.Access?.Reader, m, r.Params, _cts.Token)), cursor);

            case var m when LiveMethods.All.Contains(m):
                if (Live is null) throw new GestureException(ErrorCodes.UnknownMethod, "The live pipeline is not running in this daemon.");
                return (Response.Success(r.Id, await LiveApi.Handle(Live, _arbiter, m, r.Params, look, _cts.Token)), cursor);

            default:
                return (Response.Failure(r.Id, ErrorCodes.UnknownMethod, $"Unknown method '{r.Method}'."), cursor);
        }
    }

    private bool TokenMatches(string? token) =>
        token is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_token));

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            if (File.Exists(DaemonInfo.FilePath) && Json.Deserialize<DaemonInfo>(File.ReadAllText(DaemonInfo.FilePath)).Pid == Environment.ProcessId)
                File.Delete(DaemonInfo.FilePath);
        }
        catch { /* best effort */ }
    }
}
