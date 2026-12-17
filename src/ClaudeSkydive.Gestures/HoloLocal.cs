using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// Holo mode on the Mac: the loopback link to the glasses app (rokid-spatial). It carries newline-delimited
/// JSON: the model from the PC one way; holo on/off, picks and hand gestures the other. It is loopback
/// only, and a client must first send the secret from holo-local.json, which is readable only by this
/// user, so no other account's process can drive Revit selections through it.
/// </summary>
public sealed class HoloLocal : IDisposable
{
    public const int DefaultPort = 7314;
    private readonly TcpListener _listener;
    private readonly string _secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private StreamWriter? _client;
    private readonly SemaphoreSlim _write = new(1, 1);
    public event Action<JsonNode>? Received;
    public event Action<string>? Said;
    public event Action? ClientGone;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool HasClient { get { lock (_gate) return _client is not null; } }
    public string InfoPath { get; }

    public HoloLocal(int port = DefaultPort, string? infoPath = null)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        InfoPath = infoPath ?? Path.Combine(DaemonInfo.Directory, "holo-local.json");
    }

    public void Start()
    {
        _listener.Start();
        Directory.CreateDirectory(Path.GetDirectoryName(InfoPath)!);
        File.WriteAllText(InfoPath, new JsonObject { ["port"] = Port, ["secret"] = _secret, ["pid"] = Environment.ProcessId }.ToJsonString());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(InfoPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { return; }
            tcp.NoDelay = true;
            _ = Task.Run(() => Serve(tcp));
        }
    }

    private async Task Serve(TcpClient tcp)
    {
        using var _ = tcp;
        var stream = tcp.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var first = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            var auth = first is null ? null : JsonNode.Parse(first);
            var given = auth?["secret"]?.GetValue<string>() ?? "";
            if (auth?["t"]?.GetValue<string>() != "auth"
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(_secret)))
            {
                Said?.Invoke("refused a glasses-app connection with the wrong secret");
                return;
            }
            lock (_gate) { _client?.Dispose(); _client = writer; }
            Said?.Invoke("the glasses app connected for holo mode");
            while (await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 64 * 1024) continue;
                JsonNode? m;
                try { m = JsonNode.Parse(line); } catch (JsonException) { continue; }
                if (m is not null) Received?.Invoke(m);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or ObjectDisposedException) { }
        finally
        {
            var gone = false;
            lock (_gate) if (ReferenceEquals(_client, writer)) { _client = null; gone = true; }
            if (gone) { Said?.Invoke("the glasses app left holo mode"); ClientGone?.Invoke(); }
        }
    }

    public async Task SendAsync(JsonNode m)
    {
        StreamWriter? w;
        lock (_gate) w = _client;
        if (w is null) return;
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await w.WriteLineAsync(m.ToJsonString()).ConfigureAwait(false);
            await w.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally { _write.Release(); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { File.Delete(InfoPath); } catch { }
    }
}

/// <summary>Which link messages belong to holo mode.</summary>
public static class HoloBridgeMessages
{
    public static bool IsHolo(JsonNode m) => m["t"]?.GetValue<string>() is { } t && t.StartsWith("holo", StringComparison.Ordinal);
}
