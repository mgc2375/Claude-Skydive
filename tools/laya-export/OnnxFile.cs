using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace ClaudeSkydive.LayaExport;

/// <summary>
/// Just enough protobuf to write an ONNX model (onnx.proto field numbers), with the weights streamed:
/// the file is 1.7 GB and only one tensor is in memory at a time.
/// </summary>
internal sealed class OnnxFile
{
    public const int Float = 1, Int64 = 7, Bool = 9;

    private sealed record Weight(byte[] Head, long Bytes, Func<float[]> Read);

    private readonly List<byte[]> _nodes = new(), _small = new(), _values = new();
    private readonly List<Weight> _weights = new();
    private readonly Dictionary<string, string> _constants = new();
    private int _next;

    /// <summary>One operator; returns its first output.</summary>
    public string Op(string type, string[] inputs, params (string Name, object Value)[] attributes) => Op(type, inputs, 1, attributes)[0];

    public string[] Op(string type, string[] inputs, int outputs, params (string Name, object Value)[] attributes)
    {
        var names = Enumerable.Range(0, outputs).Select(_ => $"t{_next++}").ToArray();
        Node(type, inputs, names, attributes);
        return names;
    }

    public void Node(string type, string[] inputs, string[] outputs, params (string Name, object Value)[] attributes)
    {
        var m = new Message();
        foreach (var i in inputs) m.Text(1, i);
        foreach (var o in outputs) m.Text(2, o);
        m.Text(3, $"{type}_{_nodes.Count}");
        m.Text(4, type);
        foreach (var (name, value) in attributes)
        {
            var a = new Message();
            a.Text(1, name);
            switch (value)
            {
                case float f: a.Float(2, f); a.Int(20, 1); break;
                case int i: a.Int(3, i); a.Int(20, 2); break;
                case int[] list: foreach (var i in list) a.Int(8, i); a.Int(20, 7); break;
                default: throw new ArgumentException($"attribute {name}: {value.GetType()}");
            }
            m.Bytes(5, a.ToArray());
        }
        _nodes.Add(m.ToArray());
    }

    /// <summary>A weight, read only when the file is written.</summary>
    public string Tensor(string name, int[] shape, Func<float[]> read)
    {
        var bytes = shape.Aggregate(1L, (a, b) => a * b) * sizeof(float);
        _weights.Add(new(Head(name, shape, Float), bytes, read));
        return name;
    }

    public string Ints(params long[] values) => Small("i" + string.Join("_", values), new[] { values.Length }, Int64, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    public string Scalar(long value) => Small("s" + value, Array.Empty<int>(), Int64, BitConverter.GetBytes(value));
    public string Scalar(float value) => Small("f" + value.ToString("R", System.Globalization.CultureInfo.InvariantCulture), Array.Empty<int>(), Float, BitConverter.GetBytes(value));

    private string Small(string name, int[] shape, int type, byte[] data)
    {
        if (_constants.TryAdd(name, name))
        {
            var m = new Message();
            m.Raw(Head(name, shape, type));
            m.Bytes(9, data);
            _small.Add(m.ToArray());
        }
        return name;
    }

    private static byte[] Head(string name, int[] shape, int type)
    {
        var m = new Message();
        foreach (var d in shape) m.Int(1, d);
        m.Int(2, type);
        m.Text(8, name);
        return m.ToArray();
    }

    public void Input(string name, int type, params string[] dims) => Value(11, name, type, dims);
    public void Output(string name, int type, params string[] dims) => Value(12, name, type, dims);

    private void Value(int field, string name, int type, string[] dims)
    {
        var shape = new Message();
        foreach (var d in dims)
        {
            var dim = new Message();
            if (long.TryParse(d, out var n)) dim.Int(1, n); else dim.Text(2, d);
            shape.Bytes(1, dim.ToArray());
        }
        var tensor = new Message();
        tensor.Int(1, type);
        tensor.Bytes(2, shape.ToArray());
        var kind = new Message();
        kind.Bytes(1, tensor.ToArray());
        var value = new Message();
        value.Text(1, name);
        value.Bytes(2, kind.ToArray());
        var entry = new Message();
        entry.Bytes(field, value.ToArray());
        _values.Add(entry.ToArray());
    }

    public void Write(string path, int opset)
    {
        var small = new Message();
        foreach (var n in _nodes) small.Bytes(1, n);
        small.Text(2, "laya");
        foreach (var s in _small) small.Bytes(5, s);
        foreach (var v in _values) small.Raw(v);
        var graph = small.ToArray();

        // Each weight: its header, then field 9 (raw data), whose length must be known up front.
        var heads = _weights.Select(w =>
        {
            var data = Message.Tag(9, 2).Concat(Message.Varint((ulong)w.Bytes)).ToArray();
            var inner = w.Head.Concat(data).ToArray();
            return Message.Tag(5, 2).Concat(Message.Varint((ulong)(inner.Length + w.Bytes))).Concat(inner).ToArray();
        }).ToList();
        var size = graph.LongLength + heads.Sum(h => h.LongLength) + _weights.Sum(w => w.Bytes);
        if (size >= int.MaxValue) throw new NotSupportedException($"{size} bytes: an ONNX file is limited to 2 GB.");

        var model = new Message();
        model.Int(1, 8); // IR version 8 goes with opset 17
        model.Text(2, "claude-skydive laya-export");
        var set = new Message();
        set.Text(1, "");
        set.Int(2, opset);
        model.Bytes(8, set.ToArray());

        using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        f.Write(model.ToArray());
        f.Write(Message.Tag(7, 2));
        f.Write(Message.Varint((ulong)size));
        f.Write(graph);
        for (var i = 0; i < heads.Count; i++)
        {
            f.Write(heads[i]);
            var values = _weights[i].Read();
            if (values.LongLength * sizeof(float) != _weights[i].Bytes) throw new InvalidDataException($"weight {i} is not the size its shape says.");
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("little-endian only");
            f.Write(MemoryMarshal.AsBytes(values.AsSpan()));
        }
    }

    /// <summary>One protobuf message.</summary>
    private sealed class Message
    {
        private readonly MemoryStream _s = new();

        public static byte[] Tag(int field, int wire) => Varint((ulong)(field << 3 | wire));
        public static byte[] Varint(ulong v)
        {
            var b = new List<byte>();
            for (; v >= 0x80; v >>= 7) b.Add((byte)(v | 0x80));
            b.Add((byte)v);
            return b.ToArray();
        }

        public void Raw(byte[] b) => _s.Write(b);
        public void Int(int field, long v) { Raw(Tag(field, 0)); Raw(Varint((ulong)v)); }
        public void Bytes(int field, byte[] b) { Raw(Tag(field, 2)); Raw(Varint((ulong)b.Length)); Raw(b); }
        public void Text(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
        public void Float(int field, float v)
        {
            Raw(Tag(field, 5));
            var b = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(b, v);
            Raw(b);
        }
        public byte[] ToArray() => _s.ToArray();
    }
}
