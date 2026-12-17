using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// The local link to the glasses app (rokid-spatial) on this same Mac. Loopback UDP only, never the
/// network: it carries no camera image and nothing secret, just two numbers each way.
/// <list type="bullet">
/// <item>In, on 127.0.0.1:<see cref="DefaultGazePort"/>: <c>G &lt;seq&gt; &lt;u&gt; &lt;v&gt; &lt;on&gt;</c>, where the head ray hits the
///   remote PC's picture (0..1, top-left origin); on is 0 when the ray misses it.</item>
/// <item>Out, to 127.0.0.1:<see cref="DefaultAimPort"/>: <c>A &lt;u&gt; &lt;v&gt; &lt;state&gt;</c>, where the pointer is going, so the
///   glasses draw it at once instead of waiting for the remote-desktop video to show the PC's cursor.</item>
/// </list>
/// </summary>
public sealed class GazeLink : IDisposable
{
    public const int DefaultGazePort = 7312;
    public const int DefaultAimPort = 7313;

    private readonly UdpClient _in;
    private readonly UdpClient _out = new(AddressFamily.InterNetwork);
    private readonly IPEndPoint _aim;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private Gaze? _latest;
    private long _seq = -1;

    public GazeLink(int gazePort = DefaultGazePort, int aimPort = DefaultAimPort)
    {
        _in = new UdpClient(new IPEndPoint(IPAddress.Loopback, gazePort));
        _aim = new IPEndPoint(IPAddress.Loopback, aimPort);
        _ = Task.Run(ReceiveLoop);
    }

    public int Port => ((IPEndPoint)_in.Client.LocalEndPoint!).Port;
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    /// <summary>The newest gaze, or null if none has arrived yet.</summary>
    public Gaze? Latest { get { lock (_lock) return _latest; } }

    public void SendAim(double u, double v, AimState state)
    {
        var bytes = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"A {u:0.00000} {v:0.00000} {(int)state}"));
        try { _out.Send(bytes, bytes.Length, _aim); } catch (SocketException) { } // the glasses app is not running: fine
    }

    /// <summary>Parse one gaze datagram; null if it is not one.</summary>
    public static (long Seq, double U, double V, bool On)? Parse(ReadOnlySpan<byte> data)
    {
        var parts = Encoding.ASCII.GetString(data).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 || parts[0] != "G") return null;
        var ci = CultureInfo.InvariantCulture;
        if (!long.TryParse(parts[1], NumberStyles.Integer, ci, out var seq)
            || !double.TryParse(parts[2], NumberStyles.Float, ci, out var u) || !double.IsFinite(u)
            || !double.TryParse(parts[3], NumberStyles.Float, ci, out var v) || !double.IsFinite(v)) return null;
        return (seq, Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1), parts[4] == "1" && u is >= 0 and <= 1 && v is >= 0 and <= 1);
    }

    private async Task ReceiveLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _in.ReceiveAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (!IPAddress.IsLoopback(r.RemoteEndPoint.Address)) continue; // loopback only, whatever the OS lets through
            if (Parse(r.Buffer) is not { } g) continue;
            lock (_lock)
            {
                // A restarted glasses app starts its count again: accept a big step back as a restart.
                if (g.Seq <= _seq && _seq - g.Seq < 1000) continue;
                _seq = g.Seq;
                _latest = new Gaze(g.U, g.V, g.On, Clock());
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _in.Dispose();
        _out.Dispose();
    }
}
