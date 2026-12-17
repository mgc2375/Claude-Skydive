using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace ClaudeSkydive.Holo;

/// <summary>
/// The add-in's loopback server (docs/holo.md): listens on 127.0.0.1 only, on the preferred port or a
/// free one if it is taken. Each connection's first line must be the auth message with the right
/// secret, within <see cref="AuthTimeout"/>, or it is dropped. One client at a time: a newly
/// authenticated client replaces the old one (skydived reconnects after a dead connection).
/// Sends are queued and written by a background thread, so callers (Revit's UI thread) never block on
/// the socket. Events are raised on background threads.
/// </summary>
public sealed class HoloServer : IDisposable
{
    private readonly string _secret;
    private readonly int _preferredPort;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private TcpListener? _listener;
    private Connection? _current;
    private volatile bool _disposed;
    private int _pending;

    public HoloServer(string secret, int preferredPort = HoloLimits.DefaultPort, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(secret)) throw new ArgumentException("a secret is required", nameof(secret));
        _secret = secret;
        _preferredPort = preferredPort;
        _log = log ?? (_ => { });
    }

    /// <summary>The port actually listened on (after <see cref="Start"/>).</summary>
    public int Port { get; private set; }

    /// <summary>How long a new connection has to send its auth line.</summary>
    public TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A message from the authenticated client (unknown types and malformed lines are dropped).</summary>
    public event Action<HoloMessage>? MessageReceived;

    /// <summary>A client authenticated.</summary>
    public event Action? ClientConnected;

    /// <summary>The authenticated client went away (or was replaced).</summary>
    public event Action? ClientDisconnected;

    public bool IsClientConnected { get { lock (_gate) return _current is not null; } }

    /// <summary>Bytes queued for the current client and not yet written.</summary>
    public long QueuedBytes { get { lock (_gate) return _current is null ? 0 : Interlocked.Read(ref _current.Queued); } }

    public void Start()
    {
        if (_listener is not null) throw new InvalidOperationException("already started");
        _listener = Bind(_preferredPort) ?? Bind(0) ?? throw new IOException("could not listen on 127.0.0.1");
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(AcceptLoop) { IsBackground = true, Name = "ClaudeSkydive holo accept" }.Start();
        _log($"holo server listening on 127.0.0.1:{Port}");
    }

    private TcpListener? Bind(int port)
    {
        var l = new TcpListener(IPAddress.Loopback, port);
        try { l.ExclusiveAddressUse = true; } catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException) { }
        try { l.Start(); return l; }
        catch (SocketException ex)
        {
            if (port != 0) _log($"port {port} is taken ({ex.SocketErrorCode}); using a free port");
            return null;
        }
    }

    /// <summary>Queues a message for the client. False if no client is connected. Throws if the message is over the cap.</summary>
    public bool Send(HoloMessage message) => SendLine(message.ToLine());

    /// <summary>Queues an already serialized line (must end with '\n').</summary>
    public bool SendLine(byte[] line)
    {
        Connection? c;
        lock (_gate) c = _current;
        return c is not null && c.Enqueue(line);
    }

    /// <summary>Ends the current client's connection, if any.</summary>
    public void DropClient()
    {
        Connection? c;
        lock (_gate) { c = _current; _current = null; }
        if (c is null) return;
        c.Close();
        Raise(ClientDisconnected);
    }

    private void AcceptLoop()
    {
        while (!_disposed)
        {
            TcpClient tcp;
            try { tcp = _listener!.AcceptTcpClient(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (_disposed) return;
                _log($"accept failed: {ex.Message}");
                Thread.Sleep(200);
                continue;
            }
            if (Interlocked.Increment(ref _pending) > 8)
            {
                Interlocked.Decrement(ref _pending);
                tcp.Close(); // someone is flooding the port
                continue;
            }
            new Thread(() => Serve(tcp)) { IsBackground = true, Name = "ClaudeSkydive holo client" }.Start();
        }
    }

    private void Serve(TcpClient tcp)
    {
        Connection? conn = null;
        var authed = false;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var reader = new HoloLineReader(HoloLimits.MaxAuthLineBytes);
            var buf = new byte[16 * 1024];
            List<string> lines;
            stream.ReadTimeout = (int)AuthTimeout.TotalMilliseconds;
            while (true)
            {
                var n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                lines = reader.Push(buf, 0, n);
                if (lines.Count > 0) break;
            }
            if (!HoloAuth.CheckLine(lines[0], _secret))
            {
                _log("dropped a connection with a wrong or missing auth line");
                return;
            }
            authed = true;
            Interlocked.Decrement(ref _pending);
            stream.ReadTimeout = Timeout.Infinite;
            reader.MaxLineBytes = HoloLimits.MaxLineBytes;
            conn = new Connection(tcp, stream, _log);

            Connection? old;
            lock (_gate) { old = _current; _current = conn; }
            if (old is not null) { old.Close(); Raise(ClientDisconnected); _log("a new client replaced the old one"); }
            conn.StartWriter();
            Raise(ClientConnected);

            foreach (var l in lines.Skip(1)) Dispatch(l);
            while (!_disposed)
            {
                var n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                foreach (var l in reader.Push(buf, 0, n)) Dispatch(l);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or HoloFormatException or InvalidOperationException)
        {
            if (!_disposed) _log($"holo client connection ended: {ex.Message}");
        }
        finally
        {
            if (!authed) Interlocked.Decrement(ref _pending);
            var wasCurrent = false;
            lock (_gate)
            {
                if (conn is not null && ReferenceEquals(_current, conn)) { _current = null; wasCurrent = true; }
            }
            if (conn is not null) conn.Close();
            else tcp.Close();
            if (wasCurrent) Raise(ClientDisconnected);
        }
    }

    private void Dispatch(string line)
    {
        HoloMessage? m;
        try { m = HoloMessage.Parse(line); }
        catch (HoloFormatException ex) { _log($"ignored a malformed line: {ex.Message}"); return; }
        if (m is null || m is HoloAuthMessage) return;
        try { MessageReceived?.Invoke(m); }
        catch (Exception ex) { _log($"holo message handler failed: {ex}"); }
    }

    private void Raise(Action? e)
    {
        try { e?.Invoke(); }
        catch (Exception ex) { _log($"holo event handler failed: {ex}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _listener?.Stop(); } catch (SocketException) { }
        Connection? c;
        lock (_gate) { c = _current; _current = null; }
        c?.Close();
    }

    private sealed class Connection
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly Action<string> _log;
        private readonly BlockingCollection<byte[]> _out = new();
        public long Queued;
        private int _closed;

        public Connection(TcpClient tcp, NetworkStream stream, Action<string> log) { _tcp = tcp; _stream = stream; _log = log; }

        public void StartWriter() => new Thread(Write) { IsBackground = true, Name = "ClaudeSkydive holo send" }.Start();

        public bool Enqueue(byte[] line)
        {
            if (Volatile.Read(ref _closed) != 0) return false;
            try
            {
                Interlocked.Add(ref Queued, line.Length);
                _out.Add(line);
                return true;
            }
            catch (InvalidOperationException) { Interlocked.Add(ref Queued, -line.Length); return false; }
        }

        private void Write()
        {
            try
            {
                foreach (var b in _out.GetConsumingEnumerable())
                {
                    _stream.Write(b, 0, b.Length);
                    Interlocked.Add(ref Queued, -b.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (Volatile.Read(ref _closed) == 0) _log($"holo send failed: {ex.Message}");
            }
            finally { Close(); }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _out.CompleteAdding(); } catch (ObjectDisposedException) { }
            try { _tcp.Close(); } catch (Exception) { }
            Interlocked.Exchange(ref Queued, 0);
        }
    }
}
