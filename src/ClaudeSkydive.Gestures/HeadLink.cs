using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ClaudeSkydive.Gestures;

/// <summary>
/// Webcam head tracking for the glasses app (rokid-spatial) on this same Mac. Loopback UDP only, never the
/// network, and no image: one line per camera frame to 127.0.0.1:<see cref="DefaultPort"/>,
/// <c>H &lt;seq&gt; &lt;cx&gt; &lt;cy&gt; &lt;w&gt; &lt;h&gt; &lt;yaw&gt; &lt;pitch&gt; &lt;roll&gt; &lt;conf&gt;</c>: the biggest face's centre and size
/// as fractions of the raw (unmirrored) camera image, top-left origin, and its yaw/pitch/roll in radians as
/// Apple Vision reports them (<c>nan</c> when unknown). <c>H &lt;seq&gt; -1</c> means no face. The glasses app turns it
/// into a head position and heading in the camera's frame (RokidKit's CameraHead), which is what lets its
/// anchors stay put in the room.
/// </summary>
public sealed class HeadLink : IDisposable
{
    public const int DefaultPort = 7314;

    private readonly UdpClient _out = new(AddressFamily.InterNetwork);
    private readonly IPEndPoint _to;
    private long _seq;

    public HeadLink(int port = DefaultPort) => _to = new IPEndPoint(IPAddress.Loopback, port);

    public int Port => _to.Port;

    public static string Format(long seq, float cx, float cy, float w, float h, float yaw, float pitch, float roll, float conf)
    {
        if (cx < 0) return $"H {seq} -1";
        static string F(float v) => float.IsFinite(v) ? v.ToString("0.#####", CultureInfo.InvariantCulture) : "nan";
        return $"H {seq} {F(cx)} {F(cy)} {F(w)} {F(h)} {F(yaw)} {F(pitch)} {F(roll)} {F(conf)}";
    }

    public void Send(float cx, float cy, float w, float h, float yaw, float pitch, float roll, float conf)
    {
        var bytes = Encoding.ASCII.GetBytes(Format(Interlocked.Increment(ref _seq), cx, cy, w, h, yaw, pitch, roll, conf));
        try { _out.Send(bytes, bytes.Length, _to); } catch (SocketException) { /* nobody listening yet */ }
    }

    public void Dispose() => _out.Dispose();
}
