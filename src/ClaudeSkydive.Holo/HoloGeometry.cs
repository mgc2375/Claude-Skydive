namespace ClaudeSkydive.Holo;

/// <summary>A point in metres (Revit's axes, Z up).</summary>
public readonly struct Vec3 : IEquatable<Vec3>
{
    public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
    public double X { get; }
    public double Y { get; }
    public double Z { get; }

    /// <summary>A point in Revit's internal feet, in metres.</summary>
    public static Vec3 FromFeet(double x, double y, double z) =>
        new(x * HoloLimits.FeetToMetres, y * HoloLimits.FeetToMetres, z * HoloLimits.FeetToMetres);

    public bool Equals(Vec3 o) => X.Equals(o.X) && Y.Equals(o.Y) && Z.Equals(o.Z);
    public override bool Equals(object? obj) => obj is Vec3 v && Equals(v);
    public override int GetHashCode() { unchecked { return (X.GetHashCode() * 397 ^ Y.GetHashCode()) * 397 ^ Z.GetHashCode(); } }
    public override string ToString() => $"({X}, {Y}, {Z})";
}

/// <summary>A piece's colour, each channel 0..1.</summary>
public readonly struct Rgba : IEquatable<Rgba>
{
    public Rgba(float r, float g, float b, float a) { R = Clamp(r); G = Clamp(g); B = Clamp(b); A = Clamp(a); }
    public float R { get; }
    public float G { get; }
    public float B { get; }
    public float A { get; }

    /// <summary>The colour used when nothing gives one.</summary>
    public static Rgba Neutral => new(0.7f, 0.7f, 0.7f, 1f);

    /// <summary>A Revit material: colour bytes and transparency 0..100 (a = 1 − transparency).</summary>
    public static Rgba FromRevit(byte r, byte g, byte b, int transparencyPercent) =>
        new(r / 255f, g / 255f, b / 255f, 1f - Math.Max(0, Math.Min(100, transparencyPercent)) / 100f);

    private static float Clamp(float v) => float.IsNaN(v) ? 0f : Math.Max(0f, Math.Min(1f, v));

    public bool Equals(Rgba o) => R.Equals(o.R) && G.Equals(o.G) && B.Equals(o.B) && A.Equals(o.A);
    public override bool Equals(object? obj) => obj is Rgba c && Equals(c);
    public override int GetHashCode() { unchecked { return ((R.GetHashCode() * 397 ^ G.GetHashCode()) * 397 ^ B.GetHashCode()) * 397 ^ A.GetHashCode(); } }
    public override string ToString() => $"rgba({R}, {G}, {B}, {A})";
}

/// <summary>An axis-aligned box in metres that grows as points are added.</summary>
public sealed class Bounds
{
    private double _x0 = double.PositiveInfinity, _y0 = double.PositiveInfinity, _z0 = double.PositiveInfinity;
    private double _x1 = double.NegativeInfinity, _y1 = double.NegativeInfinity, _z1 = double.NegativeInfinity;

    public bool IsEmpty => _x0 > _x1;
    public Vec3 Min => IsEmpty ? default : new Vec3(_x0, _y0, _z0);
    public Vec3 Max => IsEmpty ? default : new Vec3(_x1, _y1, _z1);
    public Vec3 Center => IsEmpty ? default : new Vec3((_x0 + _x1) / 2, (_y0 + _y1) / 2, (_z0 + _z1) / 2);

    /// <summary>Length of the diagonal (0 when empty): how "large" an element is.</summary>
    public double Diagonal => IsEmpty ? 0 : Math.Sqrt((_x1 - _x0) * (_x1 - _x0) + (_y1 - _y0) * (_y1 - _y0) + (_z1 - _z0) * (_z1 - _z0));

    public void Add(Vec3 p)
    {
        if (double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsNaN(p.Z)) return;
        _x0 = Math.Min(_x0, p.X); _y0 = Math.Min(_y0, p.Y); _z0 = Math.Min(_z0, p.Z);
        _x1 = Math.Max(_x1, p.X); _y1 = Math.Max(_y1, p.Y); _z1 = Math.Max(_z1, p.Z);
    }

    public void Add(Bounds b)
    {
        if (b.IsEmpty) return;
        Add(b.Min);
        Add(b.Max);
    }

    /// <summary>[x0,y0,z0,x1,y1,z1], the <c>bbox</c> of <c>holo-begin</c>.</summary>
    public double[] ToArray() => IsEmpty ? new double[6] : new[] { _x0, _y0, _z0, _x1, _y1, _z1 };
}

/// <summary>One piece of an element's geometry, ready to send: vertices relative to the export origin.</summary>
public sealed class HoloPiece
{
    public HoloPiece(Rgba color, float[] vertices, ushort[] indices)
    {
        if (vertices.Length % 3 != 0) throw new ArgumentException("vertices must be x,y,z triples", nameof(vertices));
        if (indices.Length % 3 != 0) throw new ArgumentException("indices must be triangles", nameof(indices));
        if (vertices.Length / 3 > HoloLimits.MaxPieceVertices) throw new ArgumentException("too many vertices for one piece", nameof(vertices));
        if (indices.Length / 3 > HoloLimits.MaxPieceTriangles) throw new ArgumentException("too many triangles for one piece", nameof(indices));
        var n = vertices.Length / 3;
        foreach (var i in indices)
            if (i >= n) throw new ArgumentException($"index {i} is outside the piece's {n} vertices", nameof(indices));
        Color = color;
        Vertices = vertices;
        Indices = indices;
    }

    public Rgba Color { get; }

    /// <summary>x, y, z triples in metres, relative to the export origin.</summary>
    public float[] Vertices { get; }

    /// <summary>Triangle indices into <see cref="Vertices"/> (vertex number, not float offset).</summary>
    public ushort[] Indices { get; }

    public int VertexCount => Vertices.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

/// <summary>The <c>v</c> and <c>i</c> encodings: little-endian float32 / uint16, base64.</summary>
public static class HoloGeometry
{
    public static string EncodeVertices(float[] xyz)
    {
        var bytes = new byte[xyz.Length * 4];
        for (var k = 0; k < xyz.Length; k++)
        {
            var b = BitConverter.GetBytes(xyz[k]);
            if (!BitConverter.IsLittleEndian) Array.Reverse(b);
            Buffer.BlockCopy(b, 0, bytes, k * 4, 4);
        }
        return Convert.ToBase64String(bytes);
    }

    public static float[] DecodeVertices(string base64)
    {
        var bytes = FromBase64(base64);
        if (bytes.Length % 12 != 0) throw new HoloFormatException($"v is {bytes.Length} bytes, not a whole number of float32 x,y,z triples");
        var r = new float[bytes.Length / 4];
        var tmp = new byte[4];
        for (var k = 0; k < r.Length; k++)
        {
            Buffer.BlockCopy(bytes, k * 4, tmp, 0, 4);
            if (!BitConverter.IsLittleEndian) Array.Reverse(tmp);
            r[k] = BitConverter.ToSingle(tmp, 0);
        }
        return r;
    }

    public static string EncodeIndices(ushort[] indices)
    {
        var bytes = new byte[indices.Length * 2];
        for (var k = 0; k < indices.Length; k++)
        {
            bytes[k * 2] = (byte)(indices[k] & 0xFF);
            bytes[k * 2 + 1] = (byte)(indices[k] >> 8);
        }
        return Convert.ToBase64String(bytes);
    }

    public static ushort[] DecodeIndices(string base64)
    {
        var bytes = FromBase64(base64);
        if (bytes.Length % 6 != 0) throw new HoloFormatException($"i is {bytes.Length} bytes, not a whole number of uint16 triangles");
        var r = new ushort[bytes.Length / 2];
        for (var k = 0; k < r.Length; k++) r[k] = (ushort)(bytes[k * 2] | bytes[k * 2 + 1] << 8);
        return r;
    }

    private static byte[] FromBase64(string s)
    {
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { throw new HoloFormatException("not valid base64"); }
    }
}

/// <summary>
/// Collects one element's triangles (in metres, absolute) by colour and cuts them into pieces of at
/// most <see cref="HoloLimits.MaxPieceVertices"/> vertices and <see cref="HoloLimits.MaxPieceTriangles"/>
/// triangles, remapping indices into each piece's own vertex list.
/// </summary>
public sealed class ElementMeshBuilder
{
    private sealed class Open
    {
        public readonly Rgba Color;
        public readonly List<double> Xyz = new();
        public readonly List<ushort> Idx = new();
        public Open(Rgba c) => Color = c;
        public int Verts => Xyz.Count / 3;
        public int Tris => Idx.Count / 3;
    }

    private readonly List<Open> _done = new();
    private readonly Dictionary<Rgba, Open> _open = new();
    private readonly Dictionary<Vec3, ushort> _pointIndex = new(); // only for AddTriangle, for _pointPiece
    private Open? _pointPiece;

    public int TriangleCount { get; private set; }
    public int VertexCount { get; private set; }
    public Bounds Bounds { get; } = new();
    public bool IsEmpty => TriangleCount == 0;

    /// <summary>Adds an indexed mesh (for example one triangulated face). Degenerate triangles are dropped.</summary>
    public void AddMesh(Rgba color, IReadOnlyList<Vec3> vertices, IReadOnlyList<int> triangleIndices)
    {
        if (triangleIndices.Count % 3 != 0) throw new ArgumentException("triangle indices must come in threes", nameof(triangleIndices));
        var piece = OpenFor(color);
        var map = new Dictionary<int, ushort>();
        var local = new ushort[3];
        for (var t = 0; t < triangleIndices.Count; t += 3)
        {
            int a = triangleIndices[t], b = triangleIndices[t + 1], c = triangleIndices[t + 2];
            if ((uint)a >= (uint)vertices.Count || (uint)b >= (uint)vertices.Count || (uint)c >= (uint)vertices.Count)
                throw new ArgumentOutOfRangeException(nameof(triangleIndices), $"triangle {t / 3} uses a vertex outside the mesh's {vertices.Count}");
            if (a == b || b == c || a == c) continue;
            var fresh = (map.ContainsKey(a) ? 0 : 1) + (map.ContainsKey(b) ? 0 : 1) + (map.ContainsKey(c) ? 0 : 1);
            if (piece.Verts + fresh > HoloLimits.MaxPieceVertices || piece.Tris + 1 > HoloLimits.MaxPieceTriangles)
            {
                piece = Close(color);
                map.Clear();
            }
            local[0] = Local(piece, map, a, vertices);
            local[1] = Local(piece, map, b, vertices);
            local[2] = Local(piece, map, c, vertices);
            piece.Idx.Add(local[0]); piece.Idx.Add(local[1]); piece.Idx.Add(local[2]);
            TriangleCount++;
        }
    }

    /// <summary>Adds one triangle; equal points within a piece share a vertex.</summary>
    public void AddTriangle(Rgba color, Vec3 a, Vec3 b, Vec3 c)
    {
        if (a.Equals(b) || b.Equals(c) || a.Equals(c)) return;
        var piece = OpenFor(color);
        if (!ReferenceEquals(piece, _pointPiece)) { _pointIndex.Clear(); _pointPiece = piece; }
        var fresh = (_pointIndex.ContainsKey(a) ? 0 : 1) + (_pointIndex.ContainsKey(b) ? 0 : 1) + (_pointIndex.ContainsKey(c) ? 0 : 1);
        if (piece.Verts + fresh > HoloLimits.MaxPieceVertices || piece.Tris + 1 > HoloLimits.MaxPieceTriangles)
        {
            piece = Close(color);
            _pointIndex.Clear();
            _pointPiece = piece;
        }
        piece.Idx.Add(Point(piece, a));
        piece.Idx.Add(Point(piece, b));
        piece.Idx.Add(Point(piece, c));
        TriangleCount++;
    }

    /// <summary>The pieces, with vertices made relative to <paramref name="origin"/> (in double, then float32).</summary>
    public IReadOnlyList<HoloPiece> BuildPieces(Vec3 origin)
    {
        var all = new List<HoloPiece>();
        foreach (var p in _done.Concat(_open.Values))
        {
            if (p.Tris == 0) continue;
            var xyz = new float[p.Xyz.Count];
            for (var k = 0; k < xyz.Length; k += 3)
            {
                xyz[k] = (float)(p.Xyz[k] - origin.X);
                xyz[k + 1] = (float)(p.Xyz[k + 1] - origin.Y);
                xyz[k + 2] = (float)(p.Xyz[k + 2] - origin.Z);
            }
            all.Add(new HoloPiece(p.Color, xyz, p.Idx.ToArray()));
        }
        return all;
    }

    private Open OpenFor(Rgba color)
    {
        if (!_open.TryGetValue(color, out var p)) _open[color] = p = new Open(color);
        return p;
    }

    private Open Close(Rgba color)
    {
        _done.Add(_open[color]);
        var p = new Open(color);
        _open[color] = p;
        return p;
    }

    private ushort Local(Open piece, Dictionary<int, ushort> map, int global, IReadOnlyList<Vec3> vertices)
    {
        if (map.TryGetValue(global, out var l)) return l;
        l = Append(piece, vertices[global]);
        map[global] = l;
        return l;
    }

    private ushort Point(Open piece, Vec3 p)
    {
        if (_pointIndex.TryGetValue(p, out var l)) return l;
        l = Append(piece, p);
        _pointIndex[p] = l;
        return l;
    }

    private ushort Append(Open piece, Vec3 p)
    {
        var l = (ushort)piece.Verts;
        piece.Xyz.Add(p.X); piece.Xyz.Add(p.Y); piece.Xyz.Add(p.Z);
        Bounds.Add(p);
        VertexCount++;
        return l;
    }
}
