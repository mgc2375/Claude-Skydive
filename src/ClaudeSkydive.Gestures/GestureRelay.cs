using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// The gesture link through the Cloudflare relay (relay/): both machines connect out over WebSockets, the
/// relay passes binary messages between them and tells each when the other joins or leaves. The link's own
/// encryption is unchanged, so the relay only ever carries ciphertext.
/// </summary>
public static class GestureRelay
{
    /// <summary>The room for a pairing code: from the slow key, so the room name does not give the code away.</summary>
    public static string RoomFor(string code)
    {
        var mac = HMACSHA256.HashData(GestureLink.KeyFrom(code), Encoding.UTF8.GetBytes("claude-skydive relay room v1"));
        return Convert.ToHexString(mac, 0, 16).ToLowerInvariant();
    }

    public static bool IsRelay(string target) =>
        target.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("ws://", StringComparison.OrdinalIgnoreCase);

    public static Uri RoomUri(string relay, string code, string role, string? token)
    {
        var b = relay.TrimEnd('/');
        var q = $"role={role}" + (string.IsNullOrEmpty(token) ? "" : $"&token={Uri.EscapeDataString(token)}");
        return new Uri($"{b}/room/{RoomFor(code)}?{q}");
    }
}

/// <summary>One WebSocket to the relay: binary messages are the link's frames; text messages are the relay saying who is there.</summary>
public sealed class RelayConnection : IDisposable
{
    private readonly ClientWebSocket _ws = new();
    private RelayStream? _session;
    private readonly object _gate = new();

    /// <summary>The other side joined (or was already there): a new session starts.</summary>
    public event Action<RelayStream>? PeerHere;
    public event Action? PeerLeft;
    /// <summary>The other side was not connected when this one joined.</summary>
    public event Action? PeerAbsent;
    public Task? Pumping { get; private set; }

    public async Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(uri, ct).ConfigureAwait(false);
        Pumping = Task.Run(() => Pump(ct));
    }

    public RelayStream? Session { get { lock (_gate) return _session; } }

    private async Task Pump(CancellationToken ct)
    {
        var buffer = new byte[70 * 1024];
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) { EndSession(); return; }
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Text) Control(Encoding.UTF8.GetString(ms.ToArray()));
                else Session?.Deliver(ms.ToArray());
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally { EndSession(); }
    }

    private void Control(string json)
    {
        string? peer;
        try { peer = JsonDocument.Parse(json).RootElement.GetProperty("peer").GetString(); }
        catch (JsonException) { return; }
        switch (peer)
        {
            case "joined" or "present":
                EndSession();
                var s = new RelayStream(this);
                lock (_gate) _session = s;
                PeerHere?.Invoke(s);
                break;
            case "left":
                EndSession();
                PeerLeft?.Invoke();
                break;
            case "absent":
                PeerAbsent?.Invoke();
                break;
        }
    }

    private void EndSession()
    {
        RelayStream? s;
        lock (_gate) { s = _session; _session = null; }
        s?.End();
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open) throw new IOException("the relay connection is closed");
        await _ws.SendAsync(data, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    public bool Open => _ws.State == WebSocketState.Open;

    public void Dispose()
    {
        EndSession();
        try { _ws.Abort(); } catch { }
        _ws.Dispose();
    }
}

/// <summary>One session's bytes over the relay, as a stream for the link (each write is one relay message).</summary>
public sealed class RelayStream : Stream
{
    private readonly RelayConnection _owner;
    private readonly Channel<byte[]> _in = Channel.CreateUnbounded<byte[]>();
    private byte[]? _current;
    private int _pos;

    internal RelayStream(RelayConnection owner) => _owner = owner;
    internal void Deliver(byte[] data) => _in.Writer.TryWrite(data);
    internal void End() => _in.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_current is null || _pos >= _current.Length)
        {
            if (!await _in.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) return 0;
            if (_in.Reader.TryRead(out var next)) { _current = next; _pos = 0; }
        }
        var n = Math.Min(buffer.Length, _current.Length - _pos);
        _current.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => new(_owner.SendAsync(buffer, ct));
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>The receiving end through the relay: stays connected (reconnecting), serves each sender that joins.</summary>
public sealed class GestureRelayReceiver : IDisposable
{
    private readonly string _relay, _code;
    private readonly string? _token;
    private readonly byte[] _key;
    private readonly Func<string, GestureEvent, Task> _onEvent;
    private readonly CancellationTokenSource _cts = new();
    public event Action<string>? Said;
    /// <summary>Anything on the link that is not gestures (holo mode), with the channel to answer on.</summary>
    public Func<string, System.Text.Json.Nodes.JsonNode, GestureLink.Channel, Task>? OnMessage { get; set; }
    /// <summary>A paired sender connected (true) or left (false).</summary>
    public Action<GestureLink.Channel, bool>? OnChannel { get; set; }

    public GestureRelayReceiver(string relay, string code, string? token, Func<string, GestureEvent, Task> onEvent)
    {
        _relay = relay; _code = code; _token = token; _key = GestureLink.KeyFrom(code); _onEvent = onEvent;
    }

    public void Start() => _ = Task.Run(Loop);

    private async Task Loop()
    {
        var wait = TimeSpan.FromSeconds(1);
        while (!_cts.IsCancellationRequested)
        {
            using var conn = new RelayConnection();
            conn.PeerHere += s => _ = Task.Run(() => Serve(s));
            try
            {
                await conn.ConnectAsync(GestureRelay.RoomUri(_relay, _code, "receiver", _token), _cts.Token).ConfigureAwait(false);
                Said?.Invoke($"waiting for gestures through the relay {_relay}");
                wait = TimeSpan.FromSeconds(1);
                await conn.Pumping!.ConfigureAwait(false);
                Said?.Invoke("relay connection closed; reconnecting");
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
            {
                if (_cts.IsCancellationRequested) return;
                Said?.Invoke($"cannot reach the relay {_relay}: {ex.Message}");
            }
            try { await Task.Delay(wait, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            wait = TimeSpan.FromSeconds(Math.Min(30, wait.TotalSeconds * 2));
        }
    }

    private async Task Serve(RelayStream s)
    {
        GestureLink.Channel? ch = null;
        try
        {
            (ch, var device) = await GestureLink.AcceptAsync(s, _key, _cts.Token).ConfigureAwait(false);
            Said?.Invoke($"gestures from {device} connected (relay)");
            OnChannel?.Invoke(ch, true);
            try
            {
                while (await ch.ReceiveAsync(_cts.Token).ConfigureAwait(false) is { } m)
                {
                    if (GestureLink.IsGestures(m))
                        foreach (var e in GestureLink.FromMessage(m))
                            await _onEvent(device, e).ConfigureAwait(false);
                    else if (OnMessage is { } other)
                        await other(device, m, ch).ConfigureAwait(false);
                }
            }
            finally
            {
                OnChannel?.Invoke(ch, false);
                await _onEvent(device, new GestureEvent(GestureKind.Lost, 0, 0)).ConfigureAwait(false);
            }
            Said?.Invoke($"gestures from {device} disconnected");
        }
        catch (CryptographicException ex) { Said?.Invoke($"refused gestures through the relay: {ex.Message} (wrong pairing code?)"); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or WebSocketException) { Said?.Invoke($"relay session ended: {ex.Message}"); }
    }

    public void Dispose() => _cts.Cancel();
}
