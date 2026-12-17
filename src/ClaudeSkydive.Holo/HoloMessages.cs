using System.Text;

namespace ClaudeSkydive.Holo;

/// <summary>A message would serialize to more than <see cref="HoloLimits.MaxMessageBytes"/>.</summary>
public sealed class HoloMessageTooLargeException : Exception
{
    public HoloMessageTooLargeException(string type, int bytes)
        : base($"{type} message is {bytes} bytes, over the {HoloLimits.MaxMessageBytes}-byte cap") { Bytes = bytes; }
    public int Bytes { get; }
}

/// <summary>
/// One holo message (docs/holo.md). <see cref="ToJson"/> refuses anything over 48 KB;
/// <see cref="Parse"/> reads any of them, returning null for an unknown <c>t</c>.
/// </summary>
public abstract class HoloMessage
{
    /// <summary>The <c>t</c> field.</summary>
    public abstract string Type { get; }

    internal abstract void WriteFields(JsonWriter w);

    /// <summary>Compact JSON, at most <see cref="HoloLimits.MaxMessageBytes"/> UTF-8 bytes (else throws).</summary>
    public string ToJson()
    {
        var w = new JsonWriter().Begin().Prop("t", Type);
        WriteFields(w);
        var json = w.End();
        var n = Encoding.UTF8.GetByteCount(json);
        if (n > HoloLimits.MaxMessageBytes) throw new HoloMessageTooLargeException(Type, n);
        return json;
    }

    /// <summary>The UTF-8 bytes of <see cref="ToJson"/> plus '\n', as sent on the loopback hops.</summary>
    public byte[] ToLine() => Encoding.UTF8.GetBytes(ToJson() + "\n");

    public override string ToString() => ToJson();

    /// <summary>Reads one message. Null if <c>t</c> is not a holo message type; throws <see cref="HoloFormatException"/> if malformed.</summary>
    public static HoloMessage? Parse(string json)
    {
        if (JsonReader.Parse(json) is not Dictionary<string, object?> o) throw new HoloFormatException("a message must be a JSON object");
        var f = new Fields(o);
        switch (f.Str("t"))
        {
            case "auth": return new HoloAuthMessage(f.Str("secret"));
            case "holo": return new HoloToggle(f.Bool("on"), f.Has("max_tris") ? (int)Math.Min(int.MaxValue, Math.Max(0, f.Long("max_tris"))) : HoloLimits.DefaultMaxTriangles);
            case "holo-select": return new HoloSelect(f.Longs("ids"));
            case "holo-begin":
                return new HoloBegin((int)f.Long("rev"), f.StrOr("doc", ""), f.StrOr("view", ""), f.Doubles("origin", 3), f.Doubles("bbox", 6), (int)f.LongOr("elements", 0));
            case "holo-mesh":
            {
                var c = f.Doubles("rgba", 4);
                return new HoloMesh((int)f.Long("rev"), f.Long("id"), new Rgba((float)c[0], (float)c[1], (float)c[2], (float)c[3]), f.Str("v"), f.Str("i"));
            }
            case "holo-meta": return new HoloMeta((int)f.Long("rev"), f.Long("id"), f.StrOr("cat", ""), f.StrOr("name", ""), f.StrOr("level", ""));
            case "holo-end": return new HoloEnd((int)f.Long("rev"), f.LongOr("tris", 0), f.BoolOr("truncated", false));
            case "holo-del": return new HoloDel((int)f.Long("rev"), f.Longs("ids"));
            case "holo-selected": return new HoloSelected(f.Longs("ids"));
            case "holo-error": return new HoloError(f.StrOr("msg", ""));
            default: return null;
        }
    }

    /// <summary>Like <see cref="Parse"/>, but false instead of an exception for malformed input.</summary>
    public static bool TryParse(string json, out HoloMessage? message)
    {
        try { message = Parse(json); return message is not null; }
        catch (HoloFormatException) { message = null; return false; }
    }

    internal static string Cut(string? s)
    {
        s ??= "";
        if (s.Length <= HoloLimits.MaxTextLength) return s;
        var n = HoloLimits.MaxTextLength;
        if (char.IsHighSurrogate(s[n - 1])) n--;
        return s.Substring(0, n);
    }

    private sealed class Fields
    {
        private readonly Dictionary<string, object?> _o;
        public Fields(Dictionary<string, object?> o) => _o = o;
        public bool Has(string k) => _o.TryGetValue(k, out var v) && v is not null;

        private object Need(string k) =>
            _o.TryGetValue(k, out var v) && v is not null ? v : throw new HoloFormatException($"missing '{k}'");

        public string Str(string k) => Need(k) as string ?? throw new HoloFormatException($"'{k}' must be a string");
        public string StrOr(string k, string d) => Has(k) ? Str(k) : d;
        public bool Bool(string k) => Need(k) is bool b ? b : throw new HoloFormatException($"'{k}' must be true or false");
        public bool BoolOr(string k, bool d) => Has(k) ? Bool(k) : d;
        public long Long(string k) => Need(k) is JsonNumber n ? n.AsLong() : throw new HoloFormatException($"'{k}' must be a number");
        public long LongOr(string k, long d) => Has(k) ? Long(k) : d;

        public long[] Longs(string k)
        {
            if (Need(k) is not List<object?> a) throw new HoloFormatException($"'{k}' must be an array");
            return a.Select(x => x is JsonNumber n ? n.AsLong() : throw new HoloFormatException($"'{k}' must hold numbers")).ToArray();
        }

        public double[] Doubles(string k, int count)
        {
            if (Need(k) is not List<object?> a || a.Count != count) throw new HoloFormatException($"'{k}' must be an array of {count} numbers");
            return a.Select(x => x is JsonNumber n ? n.AsDouble() : throw new HoloFormatException($"'{k}' must hold numbers")).ToArray();
        }
    }
}

/// <summary><c>{"t":"auth","secret":"..."}</c>: the first line skydived sends the add-in.</summary>
public sealed class HoloAuthMessage : HoloMessage
{
    public HoloAuthMessage(string secret) => Secret = secret ?? "";
    public override string Type => "auth";
    public string Secret { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("secret", Secret);
}

/// <summary><c>{"t":"holo","on":true,"max_tris":N}</c> / <c>{"t":"holo","on":false}</c> (Mac → PC).</summary>
public sealed class HoloToggle : HoloMessage
{
    public HoloToggle(bool on, int maxTriangles = HoloLimits.DefaultMaxTriangles) { On = on; MaxTriangles = maxTriangles; }
    public override string Type => "holo";
    public bool On { get; }
    public int MaxTriangles { get; }

    internal override void WriteFields(JsonWriter w)
    {
        w.Prop("on", On);
        if (On) w.Prop("max_tris", MaxTriangles);
    }
}

/// <summary><c>{"t":"holo-select","ids":[...]}</c>: select these in Revit; empty clears (Mac → PC).</summary>
public sealed class HoloSelect : HoloMessage
{
    public HoloSelect(IReadOnlyList<long> ids) => Ids = ids ?? Array.Empty<long>();
    public override string Type => "holo-select";
    public IReadOnlyList<long> Ids { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("ids", Ids);
}

/// <summary><c>holo-begin</c>: a full export starts; drop everything held.</summary>
public sealed class HoloBegin : HoloMessage
{
    public HoloBegin(int rev, string doc, string view, IReadOnlyList<double> origin, IReadOnlyList<double> bbox, int elements)
    {
        if (origin.Count != 3) throw new ArgumentException("origin is x,y,z", nameof(origin));
        if (bbox.Count != 6) throw new ArgumentException("bbox is x0,y0,z0,x1,y1,z1", nameof(bbox));
        Rev = rev; Doc = Cut(doc); View = Cut(view); Origin = origin; Bbox = bbox; Elements = elements;
    }

    public override string Type => "holo-begin";
    public int Rev { get; }
    public string Doc { get; }
    public string View { get; }

    /// <summary>Centre of the exported box, metres; every <c>v</c> is relative to it.</summary>
    public IReadOnlyList<double> Origin { get; }

    /// <summary>x0,y0,z0,x1,y1,z1 in metres (absolute, Revit's axes).</summary>
    public IReadOnlyList<double> Bbox { get; }

    public int Elements { get; }

    internal override void WriteFields(JsonWriter w) =>
        w.Prop("rev", Rev).Prop("doc", Doc).Prop("view", View).Prop("origin", Origin).Prop("bbox", Bbox).Prop("elements", Elements);
}

/// <summary><c>holo-mesh</c>: one piece of an element's geometry.</summary>
public sealed class HoloMesh : HoloMessage
{
    public HoloMesh(int rev, long id, Rgba color, string vertices, string indices)
    {
        Rev = rev; Id = id; Color = color; V = vertices ?? ""; I = indices ?? "";
    }

    /// <summary>Encodes a piece.</summary>
    public static HoloMesh From(int rev, long id, HoloPiece piece) =>
        new(rev, id, piece.Color, HoloGeometry.EncodeVertices(piece.Vertices), HoloGeometry.EncodeIndices(piece.Indices));

    public override string Type => "holo-mesh";
    public int Rev { get; }
    public long Id { get; }
    public Rgba Color { get; }

    /// <summary>Base64 little-endian float32 x,y,z (metres, relative to origin).</summary>
    public string V { get; }

    /// <summary>Base64 little-endian uint16 triangle indices into <see cref="V"/>.</summary>
    public string I { get; }

    /// <summary>Decodes <see cref="V"/> and <see cref="I"/>, checking every index is inside the piece.</summary>
    public HoloPiece Decode() => new(Color, HoloGeometry.DecodeVertices(V), HoloGeometry.DecodeIndices(I));

    internal override void WriteFields(JsonWriter w) =>
        w.Prop("rev", Rev).Prop("id", Id).Prop("rgba", new double[] { Round(Color.R), Round(Color.G), Round(Color.B), Round(Color.A) }).Prop("v", V).Prop("i", I);

    private static double Round(float f) => Math.Round(f, 4);
}

/// <summary><c>holo-meta</c>: what element <c>id</c> is.</summary>
public sealed class HoloMeta : HoloMessage
{
    public HoloMeta(int rev, long id, string category, string name, string level)
    {
        Rev = rev; Id = id; Category = Cut(category); Name = Cut(name); Level = Cut(level);
    }

    public override string Type => "holo-meta";
    public int Rev { get; }
    public long Id { get; }
    public string Category { get; }
    public string Name { get; }
    public string Level { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("rev", Rev).Prop("id", Id).Prop("cat", Category).Prop("name", Name).Prop("level", Level);
}

/// <summary><c>holo-end</c>: the full export is complete.</summary>
public sealed class HoloEnd : HoloMessage
{
    public HoloEnd(int rev, long triangles, bool truncated) { Rev = rev; Triangles = triangles; Truncated = truncated; }
    public override string Type => "holo-end";
    public int Rev { get; }
    public long Triangles { get; }
    public bool Truncated { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("rev", Rev).Prop("tris", Triangles).Prop("truncated", Truncated);
}

/// <summary><c>holo-del</c>: forget these elements' geometry.</summary>
public sealed class HoloDel : HoloMessage
{
    public HoloDel(int rev, IReadOnlyList<long> ids) { Rev = rev; Ids = ids ?? Array.Empty<long>(); }
    public override string Type => "holo-del";
    public int Rev { get; }
    public IReadOnlyList<long> Ids { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("rev", Rev).Prop("ids", Ids);

    /// <summary>As many <c>holo-del</c> messages as it takes to keep each under the cap (none for no ids).</summary>
    public static IEnumerable<HoloDel> Split(int rev, IEnumerable<long> ids) =>
        IdChunks(ids).Select(c => new HoloDel(rev, c));

    internal static IEnumerable<long[]> IdChunks(IEnumerable<long> ids)
    {
        // Longest id is 20 characters plus a comma; keep well under the cap with room for the envelope.
        const int budget = HoloLimits.MaxMessageBytes - 256;
        var chunk = new List<long>();
        var size = 0;
        foreach (var id in ids)
        {
            var n = id.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + 1;
            if (size + n > budget && chunk.Count > 0) { yield return chunk.ToArray(); chunk.Clear(); size = 0; }
            chunk.Add(id);
            size += n;
        }
        if (chunk.Count > 0) yield return chunk.ToArray();
    }
}

/// <summary><c>holo-selected</c>: Revit's selection changed (PC → Mac).</summary>
public sealed class HoloSelected : HoloMessage
{
    public HoloSelected(IReadOnlyList<long> ids) => Ids = ids ?? Array.Empty<long>();
    public override string Type => "holo-selected";
    public IReadOnlyList<long> Ids { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("ids", Ids);

    /// <summary>
    /// The selection as one message. A selection is a whole state, so it is not split: a selection too
    /// big for one message keeps its first ids that fit (thousands).
    /// </summary>
    public static HoloSelected Fit(IEnumerable<long> ids) => new(HoloDel.IdChunks(ids).FirstOrDefault() ?? Array.Empty<long>());
}

/// <summary><c>holo-error</c>, for example "the active view is not a 3D view".</summary>
public sealed class HoloError : HoloMessage
{
    public HoloError(string message) => Message = Cut(message);
    public override string Type => "holo-error";
    public string Message { get; }
    internal override void WriteFields(JsonWriter w) => w.Prop("msg", Message);
}
