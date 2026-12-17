using System.Text.Json.Nodes;

namespace ClaudeSkydive.Gestures;

/// <summary>One hologram gesture for this frame. A and B depend on the kind (see <see cref="HoloGestures"/>).</summary>
public readonly record struct HoloGesture(string Kind, double A = 0, double B = 0);

/// <summary>
/// Hands -> hologram gestures, for holo mode. The model is turned, scaled and sliced on the Mac at the
/// frame rate; nothing here touches the PC.
/// <list type="table">
/// <item><term>one hand, pinch and move</term><description><c>rotate</c>: A = yaw, B = pitch, radians</description></item>
/// <item><term>quick pinch, barely moved</term><description><c>tap</c>: pick what you are looking at</description></item>
/// <item><term>two hands pinched, apart or together</term><description><c>scale</c>: A = factor</description></item>
/// <item><term>two hands pinched, turn like a wheel</term><description><c>twist</c>: A = radians about the vertical</description></item>
/// <item><term>two hands pinched, move together</term><description><c>move</c>: A, B = screen fractions</description></item>
/// <item><term>index + middle up, raise or lower</term><description><c>section</c>: A = fraction of the model's height</description></item>
/// <item><term>both hands index + middle up, held</term><description><c>toggle</c>: window and holo</description></item>
/// </list>
/// Palm (pause) and fist (stop) are not here: they stay with the normal recognizer and go to the PC
/// in both modes, because stopping the agents must always work.
/// </summary>
public sealed class HoloGestures
{
    public bool Mirror { get; init; } = true;
    public double RotateGain { get; init; } = Math.PI * 1.6;
    public double PinchOn { get; init; } = 0.30;
    public double PinchOff { get; init; } = 0.45;
    public TimeSpan TapFor { get; init; } = TimeSpan.FromMilliseconds(350);
    public double TapTravel { get; init; } = 0.03;
    public TimeSpan ToggleFor { get; init; } = TimeSpan.FromMilliseconds(900);

    private sealed class Track
    {
        public readonly OneEuro Fx = new(1.0, 6), Fy = new(1.0, 6);
        public double X, Y, PrevX, PrevY;
        public bool Pinch, Two, WasPinch;
        public DateTime PinchAt;
        public double PinchX, PinchY, Travel;
        public bool Seen;
    }

    private readonly List<Track> _tracks = new();
    private (double D, double Angle, double Mx, double My)? _pair;
    private DateTime? _toggleSince;
    private bool _toggleFired;

    public IReadOnlyList<HoloGesture> Next(IReadOnlyList<Hand> hands, int frameWidth, int frameHeight)
    {
        var events = new List<HoloGesture>();
        double W = frameWidth, H = frameHeight;
        foreach (var t in _tracks) t.Seen = false;
        var now = hands.Count > 0 ? hands[0].At : DateTime.UtcNow;

        foreach (var hand in hands)
        {
            var p = hand.Points;
            double X(int i) => (Mirror ? W - p[i].X : p[i].X) / W;
            double Y(int i) => p[i].Y / H;
            double D(int a, int b) => Math.Sqrt(Math.Pow((p[a].X - p[b].X) / W, 2) + Math.Pow((p[a].Y - p[b].Y) / H, 2));
            var scale = Math.Max(1e-4, D(Hand.Wrist, Hand.MiddleMcp));
            double rx = (X(Hand.IndexMcp) + X(Hand.MiddleMcp)) / 2, ry = (Y(Hand.IndexMcp) + Y(Hand.MiddleMcp)) / 2;

            // The same hand as last frame: the nearest unclaimed track.
            var track = _tracks.Where(t => !t.Seen).OrderBy(t => Math.Abs(t.X - rx) + Math.Abs(t.Y - ry)).FirstOrDefault();
            if (track is null || Math.Abs(track.X - rx) + Math.Abs(track.Y - ry) > 0.3) { track = new Track { X = rx, Y = ry }; _tracks.Add(track); }
            track.Seen = true;
            track.PrevX = track.X; track.PrevY = track.Y;
            track.X = track.Fx.Filter(rx, hand.At);
            track.Y = track.Fy.Filter(ry, hand.At);
            track.Travel += Math.Abs(track.X - track.PrevX) + Math.Abs(track.Y - track.PrevY);

            bool Up(int tip, int pip) => D(Hand.Wrist, tip) > D(Hand.Wrist, pip) * 1.15;
            bool Reaching(int tip, int mcp) => D(Hand.Wrist, tip) > D(Hand.Wrist, mcp) * 1.25;
            var pinch = Reaching(Hand.IndexTip, Hand.IndexMcp) ? D(Hand.ThumbTip, Hand.IndexTip) / scale : double.MaxValue;
            track.WasPinch = track.Pinch;
            if (!track.Pinch && pinch < PinchOn) { track.Pinch = true; track.PinchAt = hand.At; track.PinchX = track.X; track.PinchY = track.Y; track.Travel = 0; }
            else if (track.Pinch && D(Hand.ThumbTip, Hand.IndexTip) / scale > PinchOff)
            {
                track.Pinch = false;
                if (hand.At - track.PinchAt <= TapFor && track.Travel <= TapTravel && _pair is null) events.Add(new HoloGesture("tap"));
            }
            track.Two = !track.Pinch && Up(Hand.IndexTip, Hand.IndexPip) && Up(Hand.MiddleTip, Hand.MiddlePip)
                && !Up(Hand.RingTip, Hand.RingPip) && !Up(Hand.PinkyTip, Hand.PinkyPip);
        }
        _tracks.RemoveAll(t => !t.Seen);

        // One pinching hand turns the model (not straight after a two-hand grip, which would jump).
        var holding = _tracks.Where(t => t.Pinch).ToList();
        if (holding.Count == 1 && !_pairPrevWasPair && holding[0].WasPinch)
        {
            var t = holding[0];
            double dx = t.X - t.PrevX, dy = t.Y - t.PrevY;
            if (Math.Abs(dx) + Math.Abs(dy) > 1e-5) events.Add(new HoloGesture("rotate", dx * RotateGain, dy * RotateGain * 0.6));
        }
        // One hand with two fingers up (and no pinch anywhere) slides the section plane.
        var two = _tracks.Where(t => t.Two).ToList();
        if (holding.Count == 0 && two.Count == 1)
        {
            var dy = two[0].Y - two[0].PrevY;
            if (Math.Abs(dy) > 1e-5) events.Add(new HoloGesture("section", -dy * 1.5));
        }

        // Two pinching hands: scale, twist and move, from the pair's spread, angle and middle.
        var pinched = _tracks.Where(t => t.Pinch).Take(2).ToList();
        if (pinched.Count == 2)
        {
            var (a, b) = pinched[0].X <= pinched[1].X ? (pinched[0], pinched[1]) : (pinched[1], pinched[0]);
            var d = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            var angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
            double mx = (a.X + b.X) / 2, my = (a.Y + b.Y) / 2;
            if (_pair is { } prev && d > 0.02 && prev.D > 0.02)
            {
                var f = Math.Clamp(d / prev.D, 0.8, 1.25);
                if (Math.Abs(f - 1) > 1e-4) events.Add(new HoloGesture("scale", f));
                var turn = Math.IEEERemainder(angle - prev.Angle, 2 * Math.PI);
                if (Math.Abs(turn) > 1e-4) events.Add(new HoloGesture("twist", turn));
                if (Math.Abs(mx - prev.Mx) + Math.Abs(my - prev.My) > 1e-5) events.Add(new HoloGesture("move", mx - prev.Mx, my - prev.My));
            }
            _pair = (d, angle, mx, my);
            _pairPrevWasPair = true;
        }
        else
        {
            _pair = null;
            // After a two-hand grip, the hand still pinching starts turning from where it is, not with a jump.
            if (CountPinched() == 0) _pairPrevWasPair = false;
        }

        // Both hands showing two fingers, held: switch between window and holo.
        if (_tracks.Count >= 2 && _tracks.Count(t => t.Two) >= 2)
        {
            _toggleSince ??= now;
            if (!_toggleFired && now - _toggleSince.Value >= ToggleFor) { _toggleFired = true; events.Add(new HoloGesture("toggle")); }
        }
        else { _toggleSince = null; _toggleFired = false; }
        return events;
    }

    private bool _pairPrevWasPair;
    private int CountPinched() => _tracks.Count(t => t.Pinch);

    /// <summary>The batch as one message for the glasses app: {"t":"holo-g","e":[[kind,a,b],...]}.</summary>
    public static JsonObject ToMessage(IEnumerable<HoloGesture> events) => new()
    {
        ["t"] = "holo-g",
        ["e"] = new JsonArray(events.Select(e => (JsonNode)new JsonArray(e.Kind, Math.Round(e.A, 6), Math.Round(e.B, 6))).ToArray()),
    };
}
