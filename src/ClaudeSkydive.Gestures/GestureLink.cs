using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// The link between the machine with the camera (sender) and the machine being controlled (receiver).
/// TCP, every message encrypted and authenticated (AES-256-GCM) with a key made from a pairing code the
/// receiver shows once. A fresh random challenge per connection means a recorded session cannot be
/// replayed; a wrong code, a changed byte or an old message ends the connection.
/// Frame: [4-byte length][12-byte nonce][ciphertext][16-byte tag]; nonce = direction (4) + counter (8).
/// </summary>
public static class GestureLink
{
    public const int DefaultPort = 7311;
    public const int Version = 1;
    private const int MaxFrame = 64 * 1024;
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("claude-skydive gestures v1");

    /// <summary>A pairing code: 10 characters a person can read out and type (no 0/O, 1/I), shown as XXXXX-XXXXX.</summary>
    public static string NewCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var bytes = RandomNumberGenerator.GetBytes(10);
        var c = new char[10];
        for (var i = 0; i < 10; i++) c[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(c, 0, 5) + "-" + new string(c, 5, 5);
    }

    public static string Normalise(string code) => new string(code.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>The key both ends derive from the code: slow on purpose, so a code cannot be guessed offline quickly.</summary>
    public static byte[] KeyFrom(string code) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Normalise(code)), Salt, 200_000, HashAlgorithmName.SHA256, 32);

    /// <summary>One direction of an encrypted connection.</summary>
    public sealed class Channel : IDisposable
    {
        private readonly Stream _stream;
        private readonly AesGcm _aes;
        private readonly uint _sendDir, _recvDir;
        private ulong _sendCount, _recvCount;
        private readonly SemaphoreSlim _write = new(1, 1);

        internal Channel(Stream stream, byte[] key, bool isReceiver)
        {
            _stream = stream;
            _aes = new AesGcm(key, 16);
            _sendDir = isReceiver ? 2u : 1u;
            _recvDir = isReceiver ? 1u : 2u;
        }

        public async Task SendAsync(JsonNode message, CancellationToken ct)
        {
            var plain = Encoding.UTF8.GetBytes(message.ToJsonString());
            var frame = new byte[4 + 12 + plain.Length + 16];
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nonce = frame.AsSpan(4, 12);
                BinaryPrimitives.WriteUInt32BigEndian(nonce, _sendDir);
                BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], ++_sendCount);
                _aes.Encrypt(nonce, plain, frame.AsSpan(16, plain.Length), frame.AsSpan(16 + plain.Length, 16));
                BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length - 4);
                await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { _write.Release(); }
        }

        /// <summary>The next message; null when the other end closed. Throws on anything forged, changed or replayed.</summary>
        public async Task<JsonNode?> ReceiveAsync(CancellationToken ct)
        {
            var head = new byte[4];
            if (!await ReadExactly(head, ct).ConfigureAwait(false)) return null;
            var length = BinaryPrimitives.ReadInt32BigEndian(head);
            if (length < 12 + 16 || length > MaxFrame) throw new CryptographicException("bad frame length");
            var body = new byte[length];
            if (!await ReadExactly(body, ct).ConfigureAwait(false)) return null;
            var nonce = body.AsSpan(0, 12);
            if (BinaryPrimitives.ReadUInt32BigEndian(nonce) != _recvDir) throw new CryptographicException("wrong direction");
            var counter = BinaryPrimitives.ReadUInt64BigEndian(nonce[4..]);
            if (counter <= _recvCount) throw new CryptographicException("replayed message");
            var plain = new byte[length - 12 - 16];
            _aes.Decrypt(nonce, body.AsSpan(12, plain.Length), body.AsSpan(12 + plain.Length, 16), plain); // throws on a wrong key or any change
            _recvCount = counter;
            return JsonNode.Parse(plain);
        }

        private async Task<bool> ReadExactly(byte[] buffer, CancellationToken ct)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await _stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }

        public void Dispose() { _aes.Dispose(); _stream.Dispose(); }
    }

    /// <summary>Receiver side of the handshake: send a challenge, expect it back with the sender's hello.</summary>
    public static async Task<(Channel Channel, string Device)> AcceptAsync(Stream stream, byte[] key, CancellationToken ct)
    {
        var channel = new Channel(stream, key, isReceiver: true);
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        await channel.SendAsync(new JsonObject { ["t"] = "challenge", ["c"] = challenge, ["v"] = Version }, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var hello = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false)
            ?? throw new IOException("the sender left before saying hello");
        if (hello["t"]?.GetValue<string>() != "hello" || hello["c"]?.GetValue<string>() != challenge)
            throw new CryptographicException("the sender did not answer the challenge");
        return (channel, hello["device"]?.GetValue<string>() ?? "unknown device");
    }

    /// <summary>Sender side: read the challenge (proves the receiver has the same code), answer it.</summary>
    public static async Task<Channel> ConnectAsync(Stream stream, byte[] key, string device, CancellationToken ct)
    {
        var channel = new Channel(stream, key, isReceiver: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        JsonNode? challenge;
        try { challenge = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false); }
        catch (CryptographicException) { throw new CryptographicException("the pairing code does not match the other machine's"); }
        if (challenge?["t"]?.GetValue<string>() != "challenge") throw new IOException("that is not a claude-skydive gesture receiver");
        await channel.SendAsync(new JsonObject { ["t"] = "hello", ["c"] = challenge["c"]!.GetValue<string>(), ["device"] = device, ["v"] = Version }, ct).ConfigureAwait(false);
        return channel;
    }

    public static JsonObject ToMessage(IEnumerable<GestureEvent> events) => new()
    {
        ["t"] = "g",
        ["e"] = new JsonArray(events.Select(e => 
        {
            var a = new JsonArray((int)e.Kind, Math.Round(e.X, 5), Math.Round(e.Y, 5), (int)e.Button, e.Notches, e.Seq);
            if (e.DX != 0 || e.DY != 0) { a.Add((JsonNode)Math.Round(e.DX, 5)); a.Add((JsonNode)Math.Round(e.DY, 5)); }
            return (JsonNode)a;
        }).ToArray()),
    };

    public static bool IsGestures(JsonNode m) => m["t"]?.GetValue<string>() == "g";

    public static IEnumerable<GestureEvent> FromMessage(JsonNode m)
    {
        if (m["t"]?.GetValue<string>() != "g") yield break;
        foreach (var e in m["e"]?.AsArray() ?? new JsonArray())
        {
            var a = e!.AsArray();
            var kind = (GestureKind)a[0]!.GetValue<int>();
            if (!Enum.IsDefined(kind)) continue;
            var button = (MouseButton)a[3]!.GetValue<int>();
            if (!Enum.IsDefined(button)) continue;
            yield return new GestureEvent(kind, Math.Clamp(a[1]!.GetValue<double>(), 0, 1), Math.Clamp(a[2]!.GetValue<double>(), 0, 1),
                button, Math.Clamp(a[4]!.GetValue<int>(), -50, 50), a[5]!.GetValue<long>(),
                a.Count > 7 ? Math.Clamp(a[6]!.GetValue<double>(), -20, 20) : 0, a.Count > 7 ? Math.Clamp(a[7]!.GetValue<double>(), -20, 20) : 0);
        }
    }
}

/// <summary>The sending end: keeps a connection to the receiver up (reconnecting), sends events as they come.</summary>
public sealed class GestureSender : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _code;
    private readonly string? _relayToken;
    private RelayConnection? _relayConn;
    private readonly byte[] _key;
    private readonly string _device;
    private GestureLink.Channel? _channel;
    private readonly SemaphoreSlim _connect = new(1, 1);
    public string? Status { get; private set; } = "not connected yet";
    public event Action<string>? Said;
    /// <summary>Anything the other machine sends back (holo mode). Called on the link's reading task.</summary>
    public event Action<JsonNode>? Message;
    /// <summary>The link came up: a holo session should ask again for what it wants.</summary>
    public event Action? Connected;
    public bool IsConnected => _channel is not null;

    /// <summary>host and port of the receiver, or a relay URL (wss://...) as host.</summary>
    public GestureSender(string host, int port, string code, string device, string? relayToken = null)
    {
        _host = host; _port = port; _code = code; _key = GestureLink.KeyFrom(code); _device = device; _relayToken = relayToken;
    }

    private string Where => GestureRelay.IsRelay(_host) ? $"the relay {_host}" : $"{_host}:{_port}";

    /// <summary>Through the relay: join the room, wait until the receiver is there, then the same handshake.</summary>
    private async Task<GestureLink.Channel> ConnectRelayAsync(CancellationToken ct)
    {
        _relayConn?.Dispose();
        var conn = new RelayConnection();
        _relayConn = conn;
        var here = new TaskCompletionSource<RelayStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.PeerHere += s => here.TrySetResult(s);
        conn.PeerAbsent += () => here.TrySetException(new IOException("the other machine is not connected to the relay (is its skydived running with gestures on?)"));
        conn.PeerLeft += () => Drop("the other machine left the relay");
        await conn.ConnectAsync(GestureRelay.RoomUri(_host, _code, "sender", _relayToken), ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var stream = await here.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        return await GestureLink.ConnectAsync(stream, _key, _device, ct).ConfigureAwait(false);
    }

    public async Task SendAsync(IReadOnlyList<GestureEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return;
        await SendMessageAsync(GestureLink.ToMessage(events), ct).ConfigureAwait(false);
    }

    /// <summary>Send any message on the link (gestures, or holo requests). False if the other machine cannot be reached right now.</summary>
    public async Task<bool> SendMessageAsync(JsonNode message, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var ch = await EnsureAsync(ct).ConfigureAwait(false);
            if (ch is null) return false; // not reachable right now: the next frame tries again
            try { await ch.SendAsync(message.DeepClone(), ct).ConfigureAwait(false); return true; }
            catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { Drop("connection lost; reconnecting"); }
        }
        return false;
    }

    /// <summary>Read what the other machine sends back, for as long as this channel lives.</summary>
    private void StartReading(GestureLink.Channel ch)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (await ch.ReceiveAsync(CancellationToken.None).ConfigureAwait(false) is { } m) Message?.Invoke(m);
                if (ReferenceEquals(_channel, ch)) Drop("the other machine closed the link; reconnecting");
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or ObjectDisposedException or JsonException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
            {
                // A forged, changed or replayed frame ends the connection, as on the other side.
                if (ReferenceEquals(_channel, ch)) Drop($"link ended: {ex.Message}");
            }
        });
        Connected?.Invoke();
    }

    private DateTime _nextTry = DateTime.MinValue;

    private async Task<GestureLink.Channel?> EnsureAsync(CancellationToken ct)
    {
        if (_channel is not null) return _channel;
        if (DateTime.UtcNow < _nextTry) return null;
        await _connect.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_channel is not null) return _channel;
            if (GestureRelay.IsRelay(_host))
            {
                try
                {
                    _channel = await ConnectRelayAsync(ct).ConfigureAwait(false);
                    Status = $"connected through {Where}";
                    Said?.Invoke(Status);
                    StartReading(_channel);
                    return _channel;
                }
                catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or OperationCanceledException or CryptographicException or TimeoutException)
                {
                    if (ct.IsCancellationRequested) throw;
                    Status = $"cannot reach the other machine through {Where}: {(ex is OperationCanceledException or TimeoutException ? "no answer" : ex.Message)}";
                    Said?.Invoke(Status);
                    _nextTry = DateTime.UtcNow + TimeSpan.FromSeconds(ex is CryptographicException ? 10 : 3);
                    return null;
                }
            }
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await tcp.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
                _channel = await GestureLink.ConnectAsync(tcp.GetStream(), _key, _device, ct).ConfigureAwait(false);
                Status = $"connected to {_host}:{_port}";
                Said?.Invoke(Status);
                StartReading(_channel);
                return _channel;
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or CryptographicException)
            {
                tcp.Dispose();
                if (ct.IsCancellationRequested) throw;
                Status = $"cannot reach {_host}:{_port}: {(ex is OperationCanceledException ? "no answer" : ex.Message)}";
                Said?.Invoke(Status);
                _nextTry = DateTime.UtcNow + TimeSpan.FromSeconds(ex is CryptographicException ? 10 : 2);
                return null;
            }
        }
        finally { _connect.Release(); }
    }

    private void Drop(string why)
    {
        var ch = _channel;
        _channel = null;
        ch?.Dispose();
        Status = why;
        Said?.Invoke(why);
    }

    public void Dispose() { _channel?.Dispose(); _relayConn?.Dispose(); }
}

/// <summary>The receiving end: listens, accepts paired senders, hands their events on.</summary>
public sealed class GestureListener : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _key;
    private readonly Func<string, GestureEvent, Task> _onEvent;
    private readonly CancellationTokenSource _cts = new();
    public event Action<string>? Said;
    /// <summary>Anything on the link that is not gestures (holo mode), with the channel to answer on.</summary>
    public Func<string, JsonNode, GestureLink.Channel, Task>? OnMessage { get; set; }
    /// <summary>A paired sender connected (true) or left (false).</summary>
    public Action<GestureLink.Channel, bool>? OnChannel { get; set; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public GestureListener(IPAddress address, int port, string code, Func<string, GestureEvent, Task> onEvent)
    {
        _listener = new TcpListener(address, port);
        _key = GestureLink.KeyFrom(code);
        _onEvent = onEvent;
    }

    public void Start()
    {
        _listener.Start();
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
        var from = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        GestureLink.Channel? ch = null;
        try
        {
            (ch, var device) = await GestureLink.AcceptAsync(tcp.GetStream(), _key, _cts.Token).ConfigureAwait(false);
            Said?.Invoke($"gestures from {device} ({from}) connected");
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
                // Whatever ended the connection, let go of anything held.
                await _onEvent(device, new GestureEvent(GestureKind.Lost, 0, 0)).ConfigureAwait(false);
            }
            Said?.Invoke($"gestures from {device} disconnected");
        }
        catch (CryptographicException ex) { Said?.Invoke($"refused gestures from {from}: {ex.Message} (wrong pairing code?)"); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or JsonException) { Said?.Invoke($"gestures from {from} ended: {ex.Message}"); }
        finally { ch?.Dispose(); tcp.Dispose(); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
