using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ClaudeSkydive.Gestures;

/// <summary>A camera frame: 32-bit BGRA (what both macOS and Windows cameras give), rows top to bottom.</summary>
public sealed record CameraFrame(byte[] Bgra, int Width, int Height, int Stride, DateTime At);

public readonly record struct Pt(float X, float Y);

/// <summary>One hand: MediaPipe's 21 points (0 wrist, 4 thumb tip, 8 index tip, 12 middle tip...) in frame pixels.</summary>
public sealed record Hand(Pt[] Points, double Score, DateTime At)
{
    public const int Wrist = 0, ThumbTip = 4, IndexMcp = 5, IndexPip = 6, IndexTip = 8, MiddleMcp = 9, MiddlePip = 10, MiddleTip = 12,
        RingPip = 14, RingTip = 16, PinkyMcp = 17, PinkyPip = 18, PinkyTip = 20, ThumbIp = 3;
}

/// <summary>
/// Hand tracking, the way MediaPipe does it: the palm detector finds a hand (only when there is none),
/// the landmark model reads its 21 points from a rotated, upright crop, and the next frame's crop comes
/// from those points. On a CPU that is one ~5 ms model per frame once a hand is found.
/// </summary>
public sealed class HandTracker : IDisposable
{
    private const int PalmSize = 192, HandSize = 224;
    private readonly InferenceSession _palm, _hand;
    private readonly string _palmIn, _handIn;
    private readonly float[] _anchors; // x, y pairs, 2016 of them
    private Roi? _roi;

    public double DetectThreshold { get; init; } = 0.5;
    /// <summary>The landmark model's own confidence below which the hand counts as lost (detect again).</summary>
    public double TrackThreshold { get; init; } = 0.5;
    public string Device { get; }

    /// <summary>A crop of the frame: centre, side length (pixels) and rotation (radians; 0 = hand upright).</summary>
    internal readonly record struct Roi(float Cx, float Cy, float Side, float Angle);

    public HandTracker(string palmModel, string handModel, bool gpu = true)
    {
        var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = 2 };
        // Its threads busy-wait for more work by default: over a core burned between camera frames.
        so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        so.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        Device = "cpu";
        if (gpu)
        {
            try
            {
                if (OperatingSystem.IsMacOS()) { so.AppendExecutionProvider_CoreML(CoreMLFlags.COREML_FLAG_ENABLE_ON_SUBGRAPH); Device = "Core ML"; }
                else if (OperatingSystem.IsWindows()) { so.AppendExecutionProvider_DML(0); Device = "DirectML"; }
            }
            catch { Device = "cpu"; }
        }
        _palm = new InferenceSession(palmModel, so);
        _hand = new InferenceSession(handModel, so);
        _palmIn = _palm.InputMetadata.Keys.First();
        _handIn = _hand.InputMetadata.Keys.First();
        _anchors = Anchors();
    }

    /// <summary>
    /// The palm detector's SSD anchors: a 24x24 grid (stride 8) with 2 anchors per cell, then a 12x12 grid
    /// (stride 16) with 6 per cell, centres at cell middles - the same 2016 as MediaPipe's table.
    /// </summary>
    internal static float[] Anchors()
    {
        var a = new List<float>(4032);
        foreach (var (grid, per) in new[] { (24, 2), (12, 6) })
            for (var y = 0; y < grid; y++)
                for (var x = 0; x < grid; x++)
                    for (var k = 0; k < per; k++) { a.Add((x + 0.5f) / grid); a.Add((y + 0.5f) / grid); }
        return a.ToArray();
    }

    /// <summary>Forget the hand (the next frame detects again).</summary>
    public void Reset() { _roi = null; _rois.Clear(); _keeper.Reset(); }

    private readonly HandKeeper _keeper = new();

    private readonly List<Roi> _rois = new();
    private int _frames;
    /// <summary>With fewer hands than wanted, look for a new one every this many frames (detection is the slow model).</summary>
    public int RedetectEvery { get; init; } = 6;

    /// <summary>
    /// Up to <paramref name="maxHands"/> hands (two for holo mode's two-handed gestures). Each found hand is
    /// followed from its own crop as in <see cref="Track"/>; the palm detector runs only when a hand is
    /// missing, and then only every few frames, so two hands cost about two landmark passes a frame.
    /// The order is stable: a hand keeps its place while it stays in view.
    /// </summary>
    public IReadOnlyList<Hand> TrackAll(CameraFrame f, int maxHands = 2)
    {
        _frames++;
        var hands = new List<Hand>(maxHands);
        var kept = new List<Roi>(maxHands);
        foreach (var roi in _rois)
        {
            var (points, score) = Landmarks(f, roi);
            if (score < TrackThreshold) continue;
            var next = RoiFromHand(points);
            // Two crops that slid onto the same hand: keep the first.
            if (kept.Any(k => Near(k, next))) continue;
            kept.Add(next);
            hands.Add(new Hand(points, score, f.At));
        }
        if (kept.Count < maxHands && (kept.Count == 0 || _frames % RedetectEvery == 0))
        {
            foreach (var roi in DetectPalms(f, maxHands - kept.Count, kept))
            {
                var (points, score) = Landmarks(f, roi);
                if (score < TrackThreshold) continue;
                var next = RoiFromHand(points);
                if (kept.Any(k => Near(k, next))) continue;
                kept.Add(next);
                hands.Add(new Hand(points, score, f.At));
            }
        }
        _rois.Clear();
        _rois.AddRange(kept);
        return _keeper.Next(hands, f.At, maxHands);
    }

    private static bool Near(Roi a, Roi b)
    {
        var d = MathF.Sqrt((a.Cx - b.Cx) * (a.Cx - b.Cx) + (a.Cy - b.Cy) * (a.Cy - b.Cy));
        return d < 0.35f * Math.Max(a.Side, b.Side);
    }

    public Hand? Track(CameraFrame f)
    {
        if (_roi is null)
        {
            _roi = DetectPalm(f);
            if (_roi is null) return null;
        }
        var (points, score) = Landmarks(f, _roi.Value);
        if (score < TrackThreshold)
        {
            // Lost it: one more try from a fresh detection in this same frame.
            _roi = DetectPalm(f);
            if (_roi is null) return null;
            (points, score) = Landmarks(f, _roi.Value);
            if (score < TrackThreshold) { _roi = null; return null; }
        }
        _roi = RoiFromHand(points);
        return new Hand(points, score, f.At);
    }

    // ------------------------------------------------------------------ palm detection

    internal Roi? DetectPalm(CameraFrame f) => DetectPalms(f, 1, Array.Empty<Roi>()).Select(r => (Roi?)r).FirstOrDefault();

    /// <summary>The best <paramref name="max"/> palms, apart from each other and from hands already followed.</summary>
    internal List<Roi> DetectPalms(CameraFrame f, int max, IReadOnlyList<Roi> exclude)
    {
        // Letterbox the frame into 192x192, keeping its aspect.
        var r = (float)PalmSize / Math.Max(f.Width, f.Height);
        float padX = (PalmSize - f.Width * r) / 2, padY = (PalmSize - f.Height * r) / 2;
        var input = new DenseTensor<float>(new[] { 1, PalmSize, PalmSize, 3 });
        var buf = input.Buffer.Span;
        for (var y = 0; y < PalmSize; y++)
            for (var x = 0; x < PalmSize; x++)
            {
                float sx = (x + 0.5f - padX) / r - 0.5f, sy = (y + 0.5f - padY) / r - 0.5f;
                var o = (y * PalmSize + x) * 3;
                if (sx < -0.5f || sy < -0.5f || sx > f.Width - 0.5f || sy > f.Height - 0.5f) { buf[o] = buf[o + 1] = buf[o + 2] = 0; continue; }
                Sample(f, sx, sy, buf, o);
            }
        using var outputs = _palm.Run(new[] { NamedOnnxValue.CreateFromTensor(_palmIn, input) });
        // Two outputs: regressors [1, 2016, 18] (box + 7 keypoints) and scores [1, 2016, 1].
        Tensor<float>? reg = null, scores = null;
        foreach (var o in outputs)
        {
            var t = o.AsTensor<float>();
            if (t.Dimensions[^1] == 18) reg = t; else if (t.Dimensions[^1] == 1) scores = t;
        }
        if (reg is null || scores is null) throw new InvalidOperationException("unexpected palm model outputs");
        var n = _anchors.Length / 2;
        var candidates = new List<(int I, double S)>();
        for (var i = 0; i < n; i++)
        {
            var s = 1 / (1 + Math.Exp(-Math.Clamp(scores[0, i, 0], -50f, 50f)));
            if (s > DetectThreshold) candidates.Add((i, s));
        }
        Pt ToFrame(float nx, float ny) => new((nx * PalmSize - padX) / r, (ny * PalmSize - padY) / r);
        var found = new List<Roi>();
        foreach (var (best, _) in candidates.OrderByDescending(c => c.S))
        {
            if (found.Count >= max) break;
            // Keypoints 0 (wrist) and 2 (middle finger base), in letterbox-normalised units, back to frame pixels.
            Pt Kp(int k) => ToFrame(reg[0, best, 4 + 2 * k] / PalmSize + _anchors[2 * best], reg[0, best, 5 + 2 * k] / PalmSize + _anchors[2 * best + 1]);
            var box = ToFrame(reg[0, best, 0] / PalmSize + _anchors[2 * best], reg[0, best, 1] / PalmSize + _anchors[2 * best + 1]);
            float bw = reg[0, best, 2] / r, bh = reg[0, best, 3] / r;
            var angle = Upright(Kp(0), Kp(2));
            // MediaPipe's palm-to-hand crop: shifted towards the fingers by half the palm, 2.6x its size.
            var size = Math.Max(bw, bh);
            var (ux, uy) = Up(angle);
            var roi = new Roi(box.X + ux * 0.5f * size, box.Y + uy * 0.5f * size, size * 2.6f, angle);
            // Overlapping anchors fire on the same palm: keep one per hand (a cheap non-maximum suppression).
            if (found.Concat(exclude).Any(o => Near(o, roi))) continue;
            found.Add(roi);
        }
        return found;
    }

    // ------------------------------------------------------------------ landmarks

    internal (Pt[] Points, double Score) Landmarks(CameraFrame f, Roi roi)
    {
        var input = new DenseTensor<float>(new[] { 1, HandSize, HandSize, 3 });
        var buf = input.Buffer.Span;
        float cos = MathF.Cos(roi.Angle), sin = MathF.Sin(roi.Angle), step = roi.Side / HandSize;
        for (var v = 0; v < HandSize; v++)
            for (var u = 0; u < HandSize; u++)
            {
                float lx = (u + 0.5f - HandSize / 2f) * step, ly = (v + 0.5f - HandSize / 2f) * step;
                float sx = roi.Cx + lx * cos - ly * sin - 0.5f, sy = roi.Cy + lx * sin + ly * cos - 0.5f;
                var o = (v * HandSize + u) * 3;
                if (sx < -0.5f || sy < -0.5f || sx > f.Width - 0.5f || sy > f.Height - 0.5f) { buf[o] = buf[o + 1] = buf[o + 2] = 0; continue; }
                Sample(f, sx, sy, buf, o);
            }
        using var outputs = _hand.Run(new[] { NamedOnnxValue.CreateFromTensor(_handIn, input) });
        // Outputs: 21x3 image landmarks [1, 63], hand presence [1, 1], handedness [1, 1], 21x3 world landmarks [1, 63].
        var list = outputs.Select(o => o.AsTensor<float>()).ToList();
        var landmarks = list.First(t => t.Length == 63);
        var presence = list.First(t => t.Length == 1);
        var score = (double)presence.GetValue(0);
        if (score < 0 || score > 1) score = 1 / (1 + Math.Exp(-score));
        var pts = new Pt[21];
        for (var i = 0; i < 21; i++)
        {
            float lx = (landmarks.GetValue(i * 3) - HandSize / 2f) * step, ly = (landmarks.GetValue(i * 3 + 1) - HandSize / 2f) * step;
            pts[i] = new Pt(roi.Cx + lx * cos - ly * sin, roi.Cy + lx * sin + ly * cos);
        }
        return (pts, score);
    }

    /// <summary>
    /// The points MediaPipe measures the crop from: palm, knuckles and the first finger joints. The finger ends
    /// stay out of it: with them the hand reaches the model a third too small, the size jumps as fingers
    /// fold, and the fingertips it finds drift off the fingers.
    /// </summary>
    private static readonly int[] CropPoints = { 0, 1, 2, 3, 5, 6, 9, 10, 13, 14, 17, 18 };

    /// <summary>The next frame's crop: upright on wrist to middle knuckle, around <see cref="CropPoints"/>, shifted to the fingers, 2x.</summary>
    internal static Roi RoiFromHand(Pt[] p)
    {
        var angle = Upright(p[Hand.Wrist], p[Hand.MiddleMcp]);
        float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
        // Into the crop's own frame (inverse rotation about the wrist), take the box there.
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var i in CropPoints)
        {
            var q = p[i];
            float dx = q.X - p[0].X, dy = q.Y - p[0].Y;
            float lx = dx * cos + dy * sin, ly = -dx * sin + dy * cos;
            minX = Math.Min(minX, lx); maxX = Math.Max(maxX, lx); minY = Math.Min(minY, ly); maxY = Math.Max(maxY, ly);
        }
        float side = Math.Max(maxX - minX, maxY - minY);
        float lcx = (minX + maxX) / 2, lcy = (minY + maxY) / 2 - 0.1f * side;
        return new Roi(p[0].X + lcx * cos - lcy * sin, p[0].Y + lcx * sin + lcy * cos, side * 2.0f, angle);
    }

    /// <summary>The rotation that makes the wrist-to-finger direction point up in the crop.</summary>
    internal static float Upright(Pt wrist, Pt finger)
    {
        float dx = finger.X - wrist.X, dy = finger.Y - wrist.Y;
        // Crop "up" (0, -1) rotated by the angle must point along (dx, dy): sin = dx, -cos = dy.
        return MathF.Atan2(dx, -dy);
    }

    /// <summary>The crop's up direction in the frame.</summary>
    private static (float X, float Y) Up(float angle) => (MathF.Sin(angle), -MathF.Cos(angle));

    /// <summary>Bilinear sample at (x, y) frame pixels into RGB 0..1.</summary>
    private static void Sample(CameraFrame f, float x, float y, Span<float> dst, int o)
    {
        int x0 = Math.Clamp((int)MathF.Floor(x), 0, f.Width - 1), y0 = Math.Clamp((int)MathF.Floor(y), 0, f.Height - 1);
        int x1 = Math.Min(x0 + 1, f.Width - 1), y1 = Math.Min(y0 + 1, f.Height - 1);
        float ax = Math.Clamp(x - x0, 0, 1), ay = Math.Clamp(y - y0, 0, 1);
        var b = f.Bgra;
        int i00 = y0 * f.Stride + x0 * 4, i10 = y0 * f.Stride + x1 * 4, i01 = y1 * f.Stride + x0 * 4, i11 = y1 * f.Stride + x1 * 4;
        for (var c = 0; c < 3; c++)
        {
            var src = 2 - c; // BGRA -> RGB
            float top = b[i00 + src] + (b[i10 + src] - b[i00 + src]) * ax;
            float bottom = b[i01 + src] + (b[i11 + src] - b[i01 + src]) * ax;
            dst[o + c] = (top + (bottom - top) * ay) / 255f;
        }
    }

    public void Dispose()
    {
        _palm.Dispose();
        _hand.Dispose();
    }
}
