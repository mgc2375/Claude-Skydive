using Laya.Io;
using Laya.Models;

namespace ClaudeSkydive.LayaExport;

/// <summary>
/// Laya (a ModernBERT encoder and its decision head) written out as an ONNX graph, straight from the
/// checkpoint. It is the same arithmetic as the reference's forward pass: token embedding, rotary
/// attention (every third layer sees everything, the others a window), GeGLU, then two ordinary
/// transformer layers, a score per option marker and the act head. Padding is masked, so a batch gives
/// each question what it would get alone.
/// </summary>
internal static class LayaGraph
{
    private const int Opset = 17; // the newest with every operator here that DirectML and Core ML builds also take
    private const float Blocked = -1e30f; // finite, so a row with nothing to attend to is not NaN

    public static void Write(string checkpoint, string path)
    {
        using var w = new SafetensorsFile(Path.Combine(checkpoint, "model.safetensors"));
        Write(ModernBertConfig.Load(Path.Combine(checkpoint, "encoder", "config.json")), LayaConfig.Load(Path.Combine(checkpoint, "rl_agent_config.json")), w, path);
    }

    public static void Write(ModernBertConfig enc, LayaConfig cfg, SafetensorsFile w, string path)
    {
        var g = new OnnxFile();
        int d = enc.HiddenSize;

        string Weight(string name) => g.Tensor(name, w.Entry(name).Shape, () => w.ReadFloat32(name));
        string Add(string a, string b) => g.Op("Add", new[] { a, b });
        string Mul(string a, string b) => g.Op("Mul", new[] { a, b });
        string Reshape(string x, params long[] shape) => g.Op("Reshape", new[] { x, g.Ints(shape) });
        string Transpose(string x, params int[] perm) => g.Op("Transpose", new[] { x }, ("perm", perm));
        string Unsqueeze(string x, params long[] axes) => g.Op("Unsqueeze", new[] { x, g.Ints(axes) });
        string Softmax(string x) => g.Op("Softmax", new[] { x }, ("axis", -1));

        // PyTorch keeps a linear layer as [out, in]; MatMul wants it the other way round.
        string Linear(string x, string name)
        {
            var s = w.Entry(name + ".weight").Shape;
            var m = g.Op("MatMul", new[] { x, g.Tensor(name + ".weight", new[] { s[1], s[0] }, () => Turned(w.ReadFloat32(name + ".weight"), s[0], s[1])) });
            return w.Contains(name + ".bias") ? Add(m, Weight(name + ".bias")) : m;
        }
        string Norm(string x, string name, float eps) => g.Op("LayerNormalization",
            w.Contains(name + ".bias") ? new[] { x, Weight(name + ".weight"), Weight(name + ".bias") } : new[] { x, Weight(name + ".weight") }, ("axis", -1), ("epsilon", eps));
        // Exact GELU, x * (1 + erf(x / sqrt 2)) / 2. ONNX Runtime recognises it and uses its own.
        string Gelu(string x) => Mul(Mul(x, Add(g.Op("Erf", new[] { g.Op("Div", new[] { x, g.Scalar(MathF.Sqrt(2)) }) }), g.Scalar(1f))), g.Scalar(0.5f));

        g.Input("input_ids", OnnxFile.Int64, "n", "L");
        g.Input("attention_mask", OnnxFile.Int64, "n", "L");
        g.Input("marker_pos", OnnxFile.Int64, "n", "k");
        g.Input("marker_mask", OnnxFile.Bool, "n", "k");
        g.Input("qtype", OnnxFile.Int64, "n");

        var length = g.Op("Gather", new[] { g.Op("Shape", new[] { "input_ids" }), g.Scalar(1L) }, ("axis", 0));
        var lengths = Unsqueeze(length, 0);

        // Who may look at whom.
        var real = Unsqueeze(g.Op("Cast", new[] { "attention_mask" }, ("to", OnnxFile.Bool)), 1, 2); // [n,1,1,L]
        string Mask(string allowed) => g.Op("Where", new[] { allowed, g.Scalar(0f), g.Scalar(Blocked) });
        var everyone = Mask(real);
        var at = g.Op("Range", new[] { g.Scalar(0L), length, g.Scalar(1L) });
        var apart = g.Op("Abs", new[] { g.Op("Sub", new[] { Unsqueeze(at, 1), Unsqueeze(at, 0) }) });
        var nearby = Mask(g.Op("And", new[] { real, g.Op("LessOrEqual", new[] { apart, g.Scalar((long)enc.SlidingHalfWindow) }) }));

        // Rotary positions: cos and sin tables per kind of layer, cut to this batch's length.
        (string Cos, string Sin) Rope(string name, double theta)
        {
            int hd = enc.HeadDim, n = enc.MaxPositionEmbeddings;
            string Table(string part, Func<double, double> f) => g.Op("Slice", new[]
            {
                g.Tensor($"{name}.{part}", new[] { n, hd }, () =>
                {
                    var t = new float[n * hd];
                    for (var p = 0; p < n; p++)
                        for (var i = 0; i < hd; i++)
                            t[p * hd + i] = (float)f(p / Math.Pow(theta, 2.0 * (i % (hd / 2)) / hd));
                    return t;
                }), g.Ints(0), lengths, g.Ints(0),
            });
            return (Table("cos", Math.Cos), Table("sin", Math.Sin));
        }
        var far = Rope("rope.global", enc.GlobalRopeTheta);
        var near = Rope("rope.local", enc.LocalRopeTheta);
        string Rotate(string x, (string Cos, string Sin) r)
        {
            var half = g.Op("Split", new[] { x }, 2, ("axis", -1));
            return Add(Mul(x, r.Cos), Mul(g.Op("Concat", new[] { g.Op("Neg", new[] { half[1] }), half[0] }, ("axis", -1)), r.Sin));
        }

        string Attention(string qkv, int heads, string mask, (string, string)? rope)
        {
            var parts = g.Op("Split", new[] { Transpose(Reshape(qkv, 0, 0, 3, heads, d / heads), 2, 0, 3, 1, 4), g.Ints(1, 1, 1) }, 3, ("axis", 0))
                .Select(p => g.Op("Squeeze", new[] { p, g.Ints(0) })).ToArray(); // each [n, heads, L, d/heads]
            var (q, k) = (parts[0], parts[1]);
            if (rope is { } r) { q = Rotate(q, r); k = Rotate(k, r); }
            var scores = Mul(g.Op("MatMul", new[] { q, Transpose(k, 0, 1, 3, 2) }), g.Scalar(1f / MathF.Sqrt(d / heads)));
            return Reshape(Transpose(g.Op("MatMul", new[] { Softmax(Add(scores, mask)), parts[2] }), 0, 2, 1, 3), 0, 0, d);
        }

        var h = Norm(g.Op("Gather", new[] { Weight("encoder.embeddings.tok_embeddings.weight"), "input_ids" }, ("axis", 0)), "encoder.embeddings.norm", enc.NormEps);
        for (var i = 0; i < enc.NumHiddenLayers; i++)
        {
            var p = $"encoder.layers.{i}.";
            var global = enc.LayerKinds[i] == AttentionKind.Global;
            // Layer 0 has no norm of its own: the embedding was just normalised.
            var x = w.Contains(p + "attn_norm.weight") ? Norm(h, p + "attn_norm", enc.NormEps) : h;
            h = Add(h, Linear(Attention(Linear(x, p + "attn.Wqkv"), enc.NumAttentionHeads, global ? everyone : nearby, global ? far : near), p + "attn.Wo"));
            var wide = g.Op("Split", new[] { Linear(Norm(h, p + "mlp_norm", enc.NormEps), p + "mlp.Wi") }, 2, ("axis", -1));
            h = Add(h, Linear(Mul(Gelu(wide[0]), wide[1]), p + "mlp.Wo"));
        }
        h = Norm(h, "encoder.final_norm", enc.NormEps);

        // The decision head: what kind of question this is, two plain transformer layers (ReLU, no positions).
        h = Add(h, Unsqueeze(g.Op("Gather", new[] { Weight("type_emb.weight"), "qtype" }, ("axis", 0)), 1));
        for (var i = 0; i < cfg.HeadLayers; i++)
        {
            var p = $"head.layers.{i}.";
            // PyTorch names this one in_proj_weight / in_proj_bias.
            var qkv = Add(g.Op("MatMul", new[] { Norm(h, p + "norm1", 1e-5f), g.Tensor(p + "self_attn.in_proj_weight", new[] { d, 3 * d },
                () => Turned(w.ReadFloat32(p + "self_attn.in_proj_weight"), 3 * d, d)) }), Weight(p + "self_attn.in_proj_bias"));
            h = Add(h, Linear(Attention(qkv, Math.Max(1, d / 64), everyone, null), p + "self_attn.out_proj"));
            h = Add(h, Linear(g.Op("Relu", new[] { Linear(Norm(h, p + "norm2", 1e-5f), p + "linear1") }), p + "linear2"));
        }

        // A score at each option's marker; unused slots can never win.
        var where = g.Op("Expand", new[] { Unsqueeze(g.Op("Max", new[] { "marker_pos", g.Scalar(0L) }), 2), g.Ints(1, 1, d) });
        var marks = g.Op("GatherElements", new[] { h, where }, ("axis", 1));
        var scored = g.Op("Squeeze", new[] { Linear(Gelu(Linear(Norm(marks, "scorer.0", 1e-5f), "scorer.1")), "scorer.3"), g.Ints(-1) });
        g.Node("Where", new[] { "marker_mask", scored, g.Scalar(-1e4f) }, new[] { "logits" });
        g.Output("logits", OnnxFile.Float, "n", "k");

        // Act or escalate: the first token's state and how sure the answer looks.
        var prob = Softmax("logits");
        var count = g.Op("Cast", new[] { g.Op("Max", new[] { g.Op("ReduceSum", new[] { g.Op("Cast", new[] { "marker_mask" }, ("to", OnnxFile.Int64)), g.Ints(-1) }, ("keepdims", 1)), g.Scalar(2L) }) }, ("to", OnnxFile.Float));
        var surprise = Mul(prob, g.Op("Log", new[] { g.Op("Max", new[] { prob, g.Scalar(1e-9f) }) }));
        var entropy = g.Op("Div", new[] { g.Op("Neg", new[] { g.Op("ReduceSum", new[] { surprise, g.Ints(-1) }, ("keepdims", 1)) }), g.Op("Log", new[] { count }) });
        var top = g.Op("Split", new[] { g.Op("TopK", new[] { prob, g.Ints(2) }, 2, ("axis", -1))[0] }, 2, ("axis", -1));
        var first = g.Op("Gather", new[] { h, g.Scalar(0L) }, ("axis", 1));
        var sure = g.Op("Concat", new[] { first, top[0], g.Op("Sub", new[] { top[0], top[1] }), entropy, g.Op("Div", new[] { count, g.Scalar(255f) }) }, ("axis", -1));
        g.Node("Identity", new[] { Linear(Gelu(Linear(sure, "act_head.0")), "act_head.2") }, new[] { "act_logits" });
        g.Output("act_logits", OnnxFile.Float, "n", "a");

        g.Write(path, Opset);
    }

    private static float[] Turned(float[] m, int rows, int columns)
    {
        var t = new float[m.Length];
        Parallel.For(0, columns, c => { for (var r = 0; r < rows; r++) t[c * rows + r] = m[r * columns + c]; });
        return t;
    }
}
