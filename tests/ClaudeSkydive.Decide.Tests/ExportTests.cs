using ClaudeSkydive.LayaExport;
using Laya.Io;
using Laya.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ClaudeSkydive.Decide.Tests;

/// <summary>The ONNX export against the .NET Laya engine, on a small model with random weights (no download).</summary>
public class ExportTests
{
    private const int D = 128, Wide = 96, Vocab = 200;

    private static readonly ModernBertConfig Encoder = new()
    {
        HiddenSize = D, IntermediateSize = Wide, NumHiddenLayers = 4, NumAttentionHeads = 4, VocabSize = Vocab, NormEps = 1e-5f,
        NormBias = false, AttentionBias = false, MlpBias = false, LocalAttention = 8, GlobalAttentionEveryNLayers = 3,
        GlobalRopeTheta = 160000, LocalRopeTheta = 10000, MaxPositionEmbeddings = 64, PositionEmbeddingType = "absolute",
        LayerKinds = new[] { AttentionKind.Global, AttentionKind.Sliding, AttentionKind.Sliding, AttentionKind.Global },
    };
    private static readonly LayaConfig Head = new() { HeadLayers = 2, ActionCosts = new Dictionary<string, float> { ["escalate"] = 0.5f } };

    private static void WriteCheckpoint(string path)
    {
        var rnd = new Random(5);
        var all = new List<SafetensorsTensor>();
        // Weights big enough that attention is far from uniform: masks and positions must really matter.
        void Add(string name, double spread, double mean, params int[] shape) => all.Add(new(name, shape,
            Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(_ => (float)(mean + spread * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()))).ToArray(), "F32"));
        void Linear(string name, int o, int i, bool bias, double gain = 1.5) { Add(name + ".weight", gain / Math.Sqrt(i), 0, o, i); if (bias) Add(name + ".bias", 0.1, 0, o); }
        void Norm(string name, bool bias) { Add(name + ".weight", 0.2, 1, D); if (bias) Add(name + ".bias", 0.1, 0, D); }

        Add("encoder.embeddings.tok_embeddings.weight", 1, 0, Vocab, D);
        Norm("encoder.embeddings.norm", false);
        for (var l = 0; l < Encoder.NumHiddenLayers; l++)
        {
            var p = $"encoder.layers.{l}.";
            if (l > 0) Norm(p + "attn_norm", false);
            Linear(p + "attn.Wqkv", 3 * D, D, false);
            Linear(p + "attn.Wo", D, D, false);
            Norm(p + "mlp_norm", false);
            Linear(p + "mlp.Wi", 2 * Wide, D, false);
            Linear(p + "mlp.Wo", D, Wide, false);
        }
        Norm("encoder.final_norm", false);
        Add("type_emb.weight", 0.5, 0, 3, D);
        for (var l = 0; l < Head.HeadLayers; l++)
        {
            var p = $"head.layers.{l}.";
            Norm(p + "norm1", true);
            Norm(p + "norm2", true);
            Add(p + "self_attn.in_proj_weight", 1.5 / Math.Sqrt(D), 0, 3 * D, D);
            Add(p + "self_attn.in_proj_bias", 0.1, 0, 3 * D);
            Linear(p + "self_attn.out_proj", D, D, true);
            Linear(p + "linear1", 4 * D, D, true);
            Linear(p + "linear2", D, 4 * D, true);
        }
        Norm("scorer.0", true);
        Linear("scorer.1", D, D, true, 3);
        Linear("scorer.3", 1, D, true, 8); // scores as spread out as a real model's
        Linear("act_head.0", 256, D + 4, true);
        Linear("act_head.2", 2, 256, true);
        SafetensorsWriter.Write(path, all);
    }

    [Fact]
    public void The_exported_graph_computes_what_the_reference_engine_does()
    {
        var dir = Directory.CreateTempSubdirectory("laya-export");
        try
        {
            string weights = Path.Combine(dir.FullName, "model.safetensors"), onnx = Path.Combine(dir.FullName, "laya.onnx");
            WriteCheckpoint(weights);
            var rnd = new Random(9);
            int[] Tokens(int n) => Enumerable.Range(0, n).Select(_ => rnd.Next(Vocab)).ToArray();
            // Different lengths (so there is padding), numbers of options, and every question type;
            // longer than the attention window, so the window matters.
            var items = new DecisionModel.BatchItem[]
            {
                new(Tokens(40), new[] { 3, 9, 17, 25, 38 }, 0), new(Tokens(11), new[] { 2, 7 }, 1), new(Tokens(27), new[] { 0, 13, 26 }, 2), new(Tokens(3), new[] { 1, 2 }, 0),
            };
            DecisionOutput[] expected;
            using (var w = new SafetensorsFile(weights))
            {
                LayaGraph.Write(Encoder, Head, w, onnx);
                expected = new DecisionModel(Encoder, Head, w).Forward(items);
            }
            using var session = new InferenceSession(onnx);
            Check(Run(session, items), expected);                                                          // one padded batch
            for (var i = 0; i < items.Length; i++) Check(Run(session, new[] { items[i] }), new[] { expected[i] }); // and alone
        }
        finally { dir.Delete(true); }
    }

    private static void Check(DecisionOutput[] got, DecisionOutput[] expected)
    {
        for (var i = 0; i < expected.Length; i++)
        {
            for (var o = 0; o < expected[i].OptionLogits.Length; o++) Assert.Equal(expected[i].OptionLogits[o], got[i].OptionLogits[o], 1e-3f);
            for (var a = 0; a < expected[i].ActionProbabilities.Length; a++) Assert.Equal(expected[i].ActionProbabilities[a], got[i].ActionProbabilities[a], 1e-3f);
            Assert.All(got[i].OptionLogits.Skip(expected[i].OptionLogits.Length), v => Assert.Equal(-1e4f, v)); // unused slots
        }
        Assert.True(expected[0].OptionLogits.Max() - expected[0].OptionLogits.Min() > 0.1, $"the options scored nearly the same ({string.Join(", ", expected[0].OptionLogits)}): this would prove nothing");
    }

    private static DecisionOutput[] Run(InferenceSession session, DecisionModel.BatchItem[] items)
    {
        int n = items.Length, len = items.Max(i => i.TokenIds.Length), k = items.Max(i => i.MarkerPositions.Length);
        DenseTensor<long> ids = new(new[] { n, len }), att = new(new[] { n, len }), pos = new(new[] { n, k }), type = new(new[] { n });
        var mask = new DenseTensor<bool>(new[] { n, k });
        for (var i = 0; i < n; i++)
        {
            for (var t = 0; t < items[i].TokenIds.Length; t++) { ids[i, t] = items[i].TokenIds[t]; att[i, t] = 1; }
            for (var m = 0; m < items[i].MarkerPositions.Length; m++) { pos[i, m] = items[i].MarkerPositions[m]; mask[i, m] = true; }
            type[i] = items[i].Type;
        }
        using var r = session.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("attention_mask", att),
            NamedOnnxValue.CreateFromTensor("marker_pos", pos), NamedOnnxValue.CreateFromTensor("marker_mask", mask), NamedOnnxValue.CreateFromTensor("qtype", type),
        });
        Tensor<float> logits = r.First(x => x.Name == "logits").AsTensor<float>(), act = r.First(x => x.Name == "act_logits").AsTensor<float>();
        return Enumerable.Range(0, n).Select(i =>
        {
            var e = Enumerable.Range(0, act.Dimensions[1]).Select(a => MathF.Exp(act[i, a])).ToArray();
            return new DecisionOutput(Enumerable.Range(0, k).Select(o => logits[i, o]).ToArray(), e.Select(v => v / e.Sum()).ToArray());
        }).ToArray();
    }

    [Fact]
    public void The_cases_are_asked_exactly_as_the_reference_answers_were()
    {
        using var golden = System.Text.Json.JsonDocument.Parse(File.ReadAllText("laya-golden.json"));
        Assert.Equal(golden.RootElement.EnumerateArray().Select(g => g.GetProperty("state").GetString() + string.Join("|", g.GetProperty("options").EnumerateArray().Select(o => $"{o[0]}={o[1]}"))),
            Cases.Load("cases.json").Select(c => c.State + string.Join("|", c.Options.Select(o => $"{o.Name}={o.Description}"))));
    }

    [Fact]
    public void Only_decisions_that_worked_become_training_rows()
    {
        string Decision(string job, string choice) => $$"""{"job":"{{job}}","state":"Judgment: {{job}} – é","options":[{"name":"go","description":"do it"},{"name":"none","description":null}],"choice":"{{choice}}"}""";
        string Outcome(string job, string outcome, string? chosen) => $$"""{"job":"{{job}}","outcome":"{{outcome}}","chosen":{{(chosen is null ? "null" : $"\"{chosen}\"")}}}""";
        var rows = new StringWriter();
        var counts = TrainingRows.Convert(new[]
        {
            Decision("worked", "go"), Decision("overruled", "go"), Decision("rightly-nothing", "none"), Decision("failed", "go"), Decision("unfinished", "go"),
            Outcome("worked", "done", "go"), Outcome("overruled", "done", "none"), Outcome("rightly-nothing", "skipped", null), Outcome("failed", "failed", "go"),
        }, rows);
        Assert.Equal((2, 5), counts);
        Assert.Equal(new[]
        {
            """{"state":"Judgment: worked – é","question":{"type":"choice","instructions":"Which action carries out this judgment?","criteria":{"go":"do it","none":""}},"label":"go"}""",
            """{"state":"Judgment: rightly-nothing – é","question":{"type":"choice","instructions":"Which action carries out this judgment?","criteria":{"go":"do it","none":""}},"label":"none"}""",
        }, rows.ToString().TrimEnd('\n').Split('\n'));
    }
}
