using System.Net;
using System.Net.Sockets;
using System.Text;
using ClaudeSkydive.Holo;

namespace ClaudeSkydive.Holo.Tests;

public class PieceTests
{
    private static readonly Rgba Red = new(1, 0, 0, 1);
    private static readonly Rgba Glass = Rgba.FromRevit(128, 200, 255, 60);

    /// <summary>A strip grid of w×h quads: (w+1)(h+1) vertices, 2wh triangles.</summary>
    private static (List<Vec3> v, List<int> i) Grid(int w, int h)
    {
        var v = new List<Vec3>();
        for (var y = 0; y <= h; y++)
            for (var x = 0; x <= w; x++) v.Add(new Vec3(x, y, 0));
        var i = new List<int>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int a = y * (w + 1) + x, b = a + 1, c = a + w + 1, d = c + 1;
                i.AddRange(new[] { a, b, d, a, d, c });
            }
        return (v, i);
    }

    [Fact]
    public void Small_mesh_is_one_piece_with_its_own_indices()
    {
        var b = new ElementMeshBuilder();
        var (v, i) = Grid(2, 1);
        b.AddMesh(Red, v, i);
        var pieces = b.BuildPieces(default);
        var p = Assert.Single(pieces);
        Assert.Equal(6, p.VertexCount);
        Assert.Equal(4, p.TriangleCount);
        Assert.Equal(4, b.TriangleCount);
    }

    [Fact]
    public void Large_mesh_splits_within_limits_and_keeps_every_triangle()
    {
        var b = new ElementMeshBuilder();
        var (v, i) = Grid(100, 40); // 4141 vertices, 8000 triangles
        b.AddMesh(Red, v, i);
        var pieces = b.BuildPieces(default);
        Assert.True(pieces.Count >= 6);
        Assert.All(pieces, p =>
        {
            Assert.InRange(p.VertexCount, 3, HoloLimits.MaxPieceVertices);
            Assert.InRange(p.TriangleCount, 1, HoloLimits.MaxPieceTriangles);
            Assert.All(p.Indices, x => Assert.True(x < p.VertexCount));
        });
        Assert.Equal(8000, pieces.Sum(p => p.TriangleCount));
    }

    [Fact]
    public void Vertex_limit_also_splits()
    {
        // Disconnected triangles: 3 new vertices each, so 1500 vertices come before 1500 triangles.
        var b = new ElementMeshBuilder();
        var v = new List<Vec3>();
        var i = new List<int>();
        for (var t = 0; t < 1200; t++)
        {
            v.Add(new Vec3(t, 0, 0)); v.Add(new Vec3(t, 1, 0)); v.Add(new Vec3(t, 0, 1));
            i.AddRange(new[] { 3 * t, 3 * t + 1, 3 * t + 2 });
        }
        b.AddMesh(Red, v, i);
        var pieces = b.BuildPieces(default);
        Assert.Equal(new[] { 500, 500, 200 }, pieces.Select(p => p.TriangleCount));
        Assert.All(pieces, p => Assert.True(p.VertexCount <= HoloLimits.MaxPieceVertices));
    }

    [Fact]
    public void Index_remapping_reproduces_the_original_triangles()
    {
        var b = new ElementMeshBuilder();
        var (v, i) = Grid(60, 30);
        b.AddMesh(Red, v, i);
        var origin = new Vec3(10, 20, 30);
        var expected = new List<(Vec3, Vec3, Vec3)>();
        for (var t = 0; t < i.Count; t += 3) expected.Add((v[i[t]], v[i[t + 1]], v[i[t + 2]]));

        var got = new List<(Vec3, Vec3, Vec3)>();
        foreach (var p in b.BuildPieces(origin))
            for (var t = 0; t < p.Indices.Length; t += 3)
            {
                Vec3 At(int k) => new(p.Vertices[3 * k] + origin.X, p.Vertices[3 * k + 1] + origin.Y, p.Vertices[3 * k + 2] + origin.Z);
                got.Add((At(p.Indices[t]), At(p.Indices[t + 1]), At(p.Indices[t + 2])));
            }
        Assert.Equal(expected, got);
    }

    [Fact]
    public void Colours_go_to_separate_pieces_and_degenerates_are_dropped()
    {
        var b = new ElementMeshBuilder();
        b.AddTriangle(Red, new Vec3(0, 0, 0), new Vec3(1, 0, 0), new Vec3(0, 1, 0));
        b.AddTriangle(Red, new Vec3(1, 0, 0), new Vec3(1, 1, 0), new Vec3(0, 1, 0)); // shares 2 points
        b.AddTriangle(Glass, new Vec3(0, 0, 1), new Vec3(1, 0, 1), new Vec3(0, 1, 1));
        b.AddTriangle(Glass, new Vec3(0, 0, 1), new Vec3(0, 0, 1), new Vec3(0, 1, 1)); // degenerate
        b.AddMesh(Red, new[] { new Vec3(5, 5, 5), new Vec3(6, 5, 5) }, new[] { 0, 1, 1 });   // degenerate
        var pieces = b.BuildPieces(default);
        Assert.Equal(2, pieces.Count);
        var red = pieces.Single(p => p.Color.Equals(Red));
        Assert.Equal(4, red.VertexCount);
        Assert.Equal(2, red.TriangleCount);
        var glass = pieces.Single(p => p.Color.Equals(Glass));
        Assert.Equal(0.4f, glass.Color.A, 3);
        Assert.Equal(3, b.TriangleCount);
    }

    [Fact]
    public void Out_of_range_index_throws()
    {
        var b = new ElementMeshBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => b.AddMesh(Red, new[] { new Vec3(0, 0, 0) }, new[] { 0, 1, 2 }));
    }

    [Fact]
    public void Origin_relative_float_keeps_millimetres_far_from_zero()
    {
        var b = new ElementMeshBuilder();
        var far = 50_000.0; // 50 km from the Revit origin
        b.AddTriangle(Red, new Vec3(far, far, 0), new Vec3(far + 0.001, far, 0), new Vec3(far, far + 0.001, 0));
        var p = b.BuildPieces(new Vec3(far, far, 0)).Single();
        Assert.Equal(0.001f, p.Vertices[3], 6);
        Assert.Equal(new Vec3(far + 0.0005, far + 0.0005, 0).X, b.Bounds.Center.X, 9);
    }

    [Fact]
    public void Feet_convert_to_metres()
    {
        var v = Vec3.FromFeet(10, 0, -1);
        Assert.Equal(3.048, v.X, 12);
        Assert.Equal(-0.3048, v.Z, 12);
    }
}

public class EncodingTests
{
    [Fact]
    public void Vertices_round_trip_little_endian()
    {
        var xyz = new[] { 0f, 1.5f, -2.25f, float.MaxValue, float.Epsilon, -0f };
        var b64 = HoloGeometry.EncodeVertices(xyz);
        Assert.Equal(xyz, HoloGeometry.DecodeVertices(b64));
        var raw = Convert.FromBase64String(b64);
        Assert.Equal(new byte[] { 0x00, 0x00, 0xC0, 0x3F }, raw.Skip(4).Take(4)); // 1.5f, little-endian
    }

    [Fact]
    public void Indices_round_trip_little_endian()
    {
        var idx = new ushort[] { 0, 1, 1499, 258, 65535, 7 };
        var b64 = HoloGeometry.EncodeIndices(idx);
        Assert.Equal(idx, HoloGeometry.DecodeIndices(b64));
        Assert.Equal(new byte[] { 0x02, 0x01 }, Convert.FromBase64String(b64).Skip(6).Take(2)); // 258
    }

    [Fact]
    public void Bad_lengths_and_base64_are_refused()
    {
        Assert.Throws<HoloFormatException>(() => HoloGeometry.DecodeVertices(Convert.ToBase64String(new byte[8])));
        Assert.Throws<HoloFormatException>(() => HoloGeometry.DecodeIndices(Convert.ToBase64String(new byte[4])));
        Assert.Throws<HoloFormatException>(() => HoloGeometry.DecodeVertices("not base64!"));
    }

    [Fact]
    public void Mesh_message_round_trips_a_full_piece()
    {
        var verts = new float[HoloLimits.MaxPieceVertices * 3];
        var rnd = new Random(1);
        for (var k = 0; k < verts.Length; k++) verts[k] = (float)(rnd.NextDouble() * 200 - 100);
        var idx = new ushort[HoloLimits.MaxPieceTriangles * 3];
        for (var k = 0; k < idx.Length; k++) idx[k] = (ushort)rnd.Next(HoloLimits.MaxPieceVertices);
        var piece = new HoloPiece(new Rgba(0.2f, 0.4f, 0.6f, 0.5f), verts, idx);

        var json = HoloMesh.From(3, 123456789012, piece).ToJson();
        Assert.True(Encoding.UTF8.GetByteCount(json) <= HoloLimits.MaxMessageBytes);
        var back = Assert.IsType<HoloMesh>(HoloMessage.Parse(json));
        Assert.Equal(3, back.Rev);
        Assert.Equal(123456789012, back.Id);
        Assert.Equal(0.6f, back.Color.B, 4);
        var p = back.Decode();
        Assert.Equal(verts, p.Vertices);
        Assert.Equal(idx, p.Indices);
    }

    [Fact]
    public void A_piece_over_the_limits_cannot_be_made()
    {
        Assert.Throws<ArgumentException>(() => new HoloPiece(Rgba.Neutral, new float[(HoloLimits.MaxPieceVertices + 1) * 3], new ushort[3]));
        Assert.Throws<ArgumentException>(() => new HoloPiece(Rgba.Neutral, new float[9], new ushort[(HoloLimits.MaxPieceTriangles + 1) * 3]));
        Assert.Throws<ArgumentException>(() => new HoloPiece(Rgba.Neutral, new float[9], new ushort[] { 0, 1, 3 }));
    }
}

public class MessageTests
{
    [Fact]
    public void Every_message_round_trips()
    {
        HoloMessage[] all =
        {
            new HoloAuthMessage("c2VjcmV0"),
            new HoloToggle(true, 12345),
            new HoloToggle(false),
            new HoloSelect(new long[] { 123, 456 }),
            new HoloSelect(Array.Empty<long>()),
            new HoloBegin(1, "Tower \"A\"", "{3D}", new[] { 1.5, -2, 3 }, new[] { 0.0, 0, 0, 3, -4, 6 }, 812),
            new HoloMeta(1, 123, "Doors", "Single-Flush 0915 x 2134mm", "Level 1"),
            new HoloEnd(1, 1834221, true),
            new HoloDel(2, new long[] { 123, 9_000_000_000 }),
            new HoloSelected(new long[] { 7 }),
            new HoloError("the active view is not a 3D view"),
        };
        foreach (var m in all)
        {
            var json = m.ToJson();
            var back = HoloMessage.Parse(json);
            Assert.NotNull(back);
            Assert.Equal(m.GetType(), back!.GetType());
            Assert.Equal(json, back.ToJson());
        }
    }

    [Fact]
    public void Parses_the_docs_examples()
    {
        var on = Assert.IsType<HoloToggle>(HoloMessage.Parse("{\"t\":\"holo\",\"on\":true,\"max_tris\":2000000}"));
        Assert.True(on.On);
        Assert.Equal(2_000_000, on.MaxTriangles);
        var off = Assert.IsType<HoloToggle>(HoloMessage.Parse("{\"t\":\"holo\",\"on\":false}"));
        Assert.False(off.On);
        var sel = Assert.IsType<HoloSelect>(HoloMessage.Parse("{\"t\":\"holo-select\",\"ids\":[123,456]}"));
        Assert.Equal(new long[] { 123, 456 }, sel.Ids);
        var begin = Assert.IsType<HoloBegin>(HoloMessage.Parse(
            "{\"t\":\"holo-begin\",\"rev\":1,\"doc\":\"Tower A\",\"view\":\"{3D}\",\"origin\":[1,2,3],\"bbox\":[0,0,0,2,4,6],\"elements\":812}"));
        Assert.Equal("Tower A", begin.Doc);
        Assert.Equal(812, begin.Elements);
        Assert.Equal(new[] { 1.0, 2, 3 }, begin.Origin);
        Assert.Null(HoloMessage.Parse("{\"t\":\"something-else\"}"));
        Assert.Equal("{\"t\":\"holo\",\"on\":true,\"max_tris\":2000000}", new HoloToggle(true, 2_000_000).ToJson());
    }

    [Fact]
    public void Malformed_input_is_a_format_error()
    {
        Assert.Throws<HoloFormatException>(() => HoloMessage.Parse("{\"t\":\"holo\""));
        Assert.Throws<HoloFormatException>(() => HoloMessage.Parse("[1,2]"));
        Assert.Throws<HoloFormatException>(() => HoloMessage.Parse("{\"t\":\"holo-select\",\"ids\":[\"x\"]}"));
        Assert.Throws<HoloFormatException>(() => HoloMessage.Parse("{\"t\":\"holo-del\",\"ids\":[1.5],\"rev\":1}"));
        Assert.False(HoloMessage.TryParse("nope", out _));
    }

    [Fact]
    public void Strings_escape_and_unescape()
    {
        var m = new HoloMeta(1, 2, "Walls", "a \"q\" \\ \n\t é 中 \u0001", "L1");
        var back = Assert.IsType<HoloMeta>(HoloMessage.Parse(m.ToJson()));
        Assert.Equal(m.Name, back.Name);
    }

    [Fact]
    public void Messages_over_48KB_are_refused()
    {
        var big = new HoloMesh(1, 1, Rgba.Neutral, new string('A', HoloLimits.MaxMessageBytes), "");
        var ex = Assert.Throws<HoloMessageTooLargeException>(() => big.ToJson());
        Assert.True(ex.Bytes > HoloLimits.MaxMessageBytes);
        Assert.Throws<HoloMessageTooLargeException>(() => new HoloDel(1, Enumerable.Range(0, 10_000).Select(i => 1_000_000_000L + i).ToArray()).ToJson());
    }

    [Fact]
    public void Long_names_are_cut_so_meta_always_fits()
    {
        var m = new HoloMeta(1, 1, new string('c', 100_000), new string('中', 100_000), new string('"', 100_000));
        Assert.True(Encoding.UTF8.GetByteCount(m.ToJson()) <= HoloLimits.MaxMessageBytes);
        Assert.Equal(HoloLimits.MaxTextLength, m.Name.Length);
    }

    [Fact]
    public void Del_splits_to_fit_and_keeps_every_id()
    {
        var ids = Enumerable.Range(0, 20_000).Select(i => 9_000_000_000_000L + i).ToArray();
        var msgs = HoloDel.Split(4, ids).ToList();
        Assert.True(msgs.Count > 1);
        Assert.All(msgs, m => Assert.True(Encoding.UTF8.GetByteCount(m.ToJson()) <= HoloLimits.MaxMessageBytes));
        Assert.Equal(ids, msgs.SelectMany(m => m.Ids));
        Assert.All(msgs, m => Assert.Equal(4, m.Rev));
        Assert.Empty(HoloDel.Split(1, Array.Empty<long>()));
    }

    [Fact]
    public void Selected_is_one_message_that_fits()
    {
        var ids = Enumerable.Range(0, 20_000).Select(i => 9_000_000_000_000L + i).ToArray();
        var m = HoloSelected.Fit(ids);
        Assert.True(Encoding.UTF8.GetByteCount(m.ToJson()) <= HoloLimits.MaxMessageBytes);
        Assert.Equal(ids.Take(m.Ids.Count), m.Ids);
        Assert.Empty(HoloSelected.Fit(Array.Empty<long>()).Ids);
    }

    [Fact]
    public void Endpoint_file_round_trips()
    {
        var path = Path.Combine(Path.GetTempPath(), "holo-" + Guid.NewGuid().ToString("N"), "revit.json");
        try
        {
            new HoloEndpoint(7316, "abc+/=", 42).Write(path);
            new HoloEndpoint(7317, "def", 43).Write(path); // replaces
            var e = HoloEndpoint.Read(path);
            Assert.Equal(7317, e.Port);
            Assert.Equal("def", e.Secret);
            Assert.Equal(43, e.Pid);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}

public class AuthTests
{
    [Fact]
    public void Secret_is_32_random_bytes()
    {
        var a = HoloAuth.NewSecret();
        Assert.Equal(32, Convert.FromBase64String(a).Length);
        Assert.NotEqual(a, HoloAuth.NewSecret());
    }

    [Fact]
    public void Auth_line_check()
    {
        var s = HoloAuth.NewSecret();
        Assert.True(HoloAuth.CheckLine("{\"t\":\"auth\",\"secret\":\"" + s + "\"}", s));
        Assert.True(HoloAuth.CheckLine(new HoloAuthMessage(s).ToJson(), s));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"auth\",\"secret\":\"" + s + "x\"}", s));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"auth\",\"secret\":\"\"}", s));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"auth\"}", s));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"holo\",\"on\":true,\"secret\":\"" + s + "\"}", s));
        Assert.False(HoloAuth.CheckLine("garbage", s));
        Assert.False(HoloAuth.CheckLine(null, s));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"auth\",\"secret\":\"\"}", ""));
        Assert.False(HoloAuth.CheckLine("{\"t\":\"auth\",\"secret\":\"" + new string('a', 5000) + "\"}", new string('a', 5000)));
    }

    [Fact]
    public void Line_reader_splits_and_caps()
    {
        var r = new HoloLineReader(16);
        var b = Encoding.UTF8.GetBytes("ab\r\ncd\n\nef");
        Assert.Equal(new[] { "ab", "cd" }, r.Push(b, 0, b.Length));
        var c = Encoding.UTF8.GetBytes("g\n");
        Assert.Equal(new[] { "efg" }, r.Push(c, 0, c.Length));
        var big = Encoding.UTF8.GetBytes(new string('x', 17));
        Assert.Throws<HoloFormatException>(() => r.Push(big, 0, big.Length));
    }
}

public class ServerTests
{
    private static (TcpClient tcp, StreamReader reader, StreamWriter writer) Connect(int port)
    {
        var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        s.ReadTimeout = 5000;
        return (tcp, new StreamReader(s, Encoding.UTF8), new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true });
    }

    [Fact]
    public void Authenticated_client_talks_both_ways_and_wrong_secret_is_dropped()
    {
        var secret = HoloAuth.NewSecret();
        using var server = new HoloServer(secret, 0);
        var got = new System.Collections.Concurrent.BlockingCollection<HoloMessage>();
        var connected = new ManualResetEventSlim();
        var gone = new ManualResetEventSlim();
        server.MessageReceived += got.Add;
        server.ClientConnected += connected.Set;
        server.ClientDisconnected += gone.Set;
        server.Start();
        Assert.True(server.Port > 0);

        // wrong secret: dropped, no messages
        var (bad, badReader, badWriter) = Connect(server.Port);
        badWriter.WriteLine(new HoloAuthMessage("wrong").ToJson());
        badWriter.WriteLine(new HoloToggle(true).ToJson());
        Assert.Null(badReader.ReadLine());
        bad.Dispose();
        Assert.False(connected.IsSet);

        // right secret, with a message in the same write as the auth line
        var (tcp, reader, writer) = Connect(server.Port);
        writer.Write(new HoloAuthMessage(secret).ToJson() + "\n" + new HoloToggle(true, 99).ToJson() + "\n");
        Assert.True(got.TryTake(out var m, 5000));
        Assert.Equal(99, Assert.IsType<HoloToggle>(m).MaxTriangles);
        Assert.True(connected.IsSet);
        Assert.True(server.Send(new HoloError("hi")));
        Assert.Equal("{\"t\":\"holo-error\",\"msg\":\"hi\"}", reader.ReadLine());

        tcp.Dispose();
        Assert.True(gone.Wait(5000));
        Assert.False(server.IsClientConnected);
        Assert.False(server.Send(new HoloError("nobody")));
    }

    [Fact]
    public void Taken_port_falls_back_to_a_free_one()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            var taken = ((IPEndPoint)blocker.LocalEndpoint).Port;
            using var server = new HoloServer("s", taken);
            server.Start();
            Assert.NotEqual(taken, server.Port);
        }
        finally { blocker.Stop(); }
    }
}
