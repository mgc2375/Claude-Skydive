using System.Diagnostics;
using Laya.Models;
using Laya.Runtime;
using Laya.Tokenizers;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ClaudeSkydive.Board;

namespace ClaudeSkydive.Decide;

public sealed record LayaOptions
{
    /// <summary>A Laya checkpoint directory (tokenizer/, rl_agent_config.json, and model.safetensors for the managed engine).</summary>
    public required string CheckpointDirectory { get; init; }
    /// <summary>
    /// An int8 ONNX model (fast path). Optional, and only used after it agrees with the exact model on
    /// this machine: int8 Laya changed decisions on some CPUs.
    /// </summary>
    public string? FastModel { get; init; }
    /// <summary>The fp32 ONNX model (exact). Optional.</summary>
    public string? ExactModel { get; init; }
    /// <summary>Use the GPU: DirectML on Windows, Core ML on macOS, when the native runtime has it.</summary>
    public bool UseGpu { get; init; } = true;
    /// <summary>The fast path's answer is kept only when its top probability reaches this; otherwise the exact model decides.</summary>
    public double FastAcceptAt { get; init; } = 0.85;
    public int Threads { get; init; } = 0;
    public string Instructions { get; init; } = "Which action carries out this judgment?";
}

/// <summary>
/// Laya as the decision model, with no Python at run time. The int8 model is ~3x faster on CPU but
/// reports lower probabilities than the exact model (measured: same choices, lower confidence), so
/// a low-confidence fast answer is re-decided by the exact model rather than trusted or rejected.
/// </summary>
public sealed class LayaDecider : IDecider, IDisposable
{
    private readonly LayaOptions _o;
    private readonly HuggingFaceTokenizer _tok;
    private readonly LayaConfig _cfg;
    private readonly InferenceSession? _fast, _exact;
    private readonly Laya.Agent? _managed;
    private readonly object _managedGate = new();

    public string Name { get; }
    /// <summary>Why an installed int8 model is not being used, or null.</summary>
    public string? FastPathProblem { get; }
    public string Device { get; private set; } = "cpu";

    public LayaDecider(LayaOptions options)
    {
        _o = options;
        var dir = options.CheckpointDirectory;
        _tok = HuggingFaceTokenizer.FromDirectory(Path.Combine(dir, "tokenizer"));
        _cfg = LayaConfig.Load(Path.Combine(dir, "rl_agent_config.json"));
        if (options.ExactModel is { } e && File.Exists(e)) _exact = Open(e);
        if (options.FastModel is { } f && File.Exists(f))
        {
            _fast = Open(f);
            FastPathProblem = _exact is null ? "no exact model to check the fast one against" : CheckFastPath();
            if (FastPathProblem is not null) { _fast.Dispose(); _fast = null; }
        }
        if (_fast is null && _exact is null) _managed = Laya.Agent.FromDirectory(dir);
        Name = _managed is not null ? "laya (managed)" :
            _fast is not null && _exact is not null ? $"laya int8+fp32 ({Device})" :
            _fast is not null ? $"laya int8 ({Device})" : $"laya fp32 ({Device})";
    }

    /// <summary>Probe decisions the fast model must get exactly as the exact model does, on this machine's CPU.</summary>
    private static readonly (string State, string[] Options)[] Probes =
    {
        ("Judgment: door D-14 has no fire rating; Part B requires FD30S. Set its Fire Rating parameter to FD30S.", new[] { "set_parameter", "move_element", "delete_element", "change_type", "none" }),
        ("Judgment: the door is 600 mm too far left of the opening; move it 600 mm to the right.", new[] { "set_parameter", "move_element", "delete_element", "change_type", "none" }),
        ("Judgment: two identical extinguishers are stacked at the same spot; remove the duplicate.", new[] { "set_parameter", "move_element", "delete_element", "change_type", "none" }),
        ("Judgment: the plant room door already meets the standard. No change needed.", new[] { "set_parameter", "move_element", "delete_element", "change_type", "none" }),
        ("Judgment: door D-21 must be swapped to the 926 x 2040 FD30S door type.", new[] { "set_parameter", "move_element", "delete_element", "change_type", "none" }),
        ("Judgment: a warning dialog asks to confirm; press OK to continue.", new[] { "click_ok", "click_cancel", "none" }),
    };

    private string? CheckFastPath()
    {
        var requests = Probes.Select(p => new DecisionRequest(p.State, p.Options.Select(o => (o, (string?)null)).ToList())).ToList();
        var questions = requests.Select(Question).ToList();
        var fast = Run(_fast!, requests, questions);
        var exact = Run(_exact!, requests, questions);
        for (var i = 0; i < requests.Count; i++)
        {
            int fi = Array.IndexOf(fast[i], fast[i].Max()), ei = Array.IndexOf(exact[i], exact[i].Max());
            if (fi != ei) return $"the int8 model chose '{requests[i].Options[fi].Name}' where the exact model chose '{requests[i].Options[ei].Name}' on this CPU";
            if (fast[i][fi] > exact[i][ei] + 0.05) return "the int8 model is more confident than the exact model on this CPU";
        }
        return null;
    }

    private InferenceSession Open(string path)
    {
        var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        if (_o.Threads > 0) so.IntraOpNumThreads = _o.Threads;
        if (_o.UseGpu)
        {
            try
            {
                if (OperatingSystem.IsMacOS())
                {
                    // Apple silicon: the Neural Engine / GPU through Core ML, CPU for anything it cannot take.
                    so.AppendExecutionProvider_CoreML(CoreMLFlags.COREML_FLAG_ENABLE_ON_SUBGRAPH);
                    Device = "Neural Engine / GPU (Core ML)";
                }
                else
                {
                    so.AppendExecutionProvider_DML(0);
                    Device = "gpu (DirectML)";
                }
            }
            catch { /* this native build has no DirectML / Core ML, or no GPU: CPU */ }
        }
        return new InferenceSession(path, so);
    }

    public Task<IReadOnlyList<Decision>> DecideAsync(IReadOnlyList<DecisionRequest> requests, CancellationToken ct) =>
        Task.Run<IReadOnlyList<Decision>>(() => Decide(requests), ct);

    internal IReadOnlyList<Decision> Decide(IReadOnlyList<DecisionRequest> requests)
    {
        if (requests.Count == 0) return Array.Empty<Decision>();
        if (_managed is not null) return DecideManaged(requests);

        var questions = requests.Select(Question).ToList();
        var sw = Stopwatch.StartNew();
        var first = Run(_fast ?? _exact!, requests, questions);
        var label = _fast is not null ? "laya int8" : "laya fp32";
        var results = first.Select(p => (Probs: p, Engine: label)).ToArray();

        if (_fast is not null && _exact is not null)
        {
            var unsure = Enumerable.Range(0, requests.Count).Where(i => first[i].Max() < _o.FastAcceptAt).ToList();
            if (unsure.Count > 0)
            {
                var again = Run(_exact, unsure.Select(i => requests[i]).ToList(), unsure.Select(i => questions[i]).ToList());
                for (var j = 0; j < unsure.Count; j++) results[unsure[j]] = (again[j], "laya fp32 (confirmed)");
            }
        }
        var ms = sw.ElapsedMilliseconds;
        return requests.Select((r, i) => ToDecision(r, results[i].Probs, results[i].Engine, ms)).ToList();
    }

    private Question Question(DecisionRequest r) =>
        Laya.Runtime.Question.Choice(_o.Instructions, r.Options.Select(o => (o.Name, (object?)o.Description)).ToArray());

    /// <summary>One batched ONNX Runtime pass; returns calibrated probabilities per request, in option order.</summary>
    private List<double[]> Run(InferenceSession session, IReadOnlyList<DecisionRequest> requests, IReadOnlyList<Question> questions)
    {
        var seqs = requests.Select((r, i) => SequenceBuilder.Build(_tok, r.State, questions[i], _cfg.MaxLength, _cfg.HeadMaxLength, null, false)).ToList();
        for (var i = 0; i < seqs.Count; i++)
            if (seqs[i].MarkerPositions.Length != requests[i].Options.Count)
                throw new InvalidOperationException($"only {seqs[i].MarkerPositions.Length} of {requests[i].Options.Count} options fit the model's question budget; use fewer or shorter options.");

        int n = seqs.Count, len = seqs.Max(s => s.TokenIds.Length), k = Math.Max(2, seqs.Max(s => s.MarkerPositions.Length));
        var ids = new DenseTensor<long>(new[] { n, len });
        var att = new DenseTensor<long>(new[] { n, len });
        var mpos = new DenseTensor<long>(new[] { n, k });
        var mmask = new DenseTensor<bool>(new[] { n, k });
        var qtype = new DenseTensor<long>(new[] { n });
        for (var i = 0; i < n; i++)
        {
            var s = seqs[i];
            for (var t = 0; t < len; t++) ids[i, t] = t < s.TokenIds.Length ? s.TokenIds[t] : _tok.PadTokenId;
            for (var t = 0; t < s.TokenIds.Length; t++) att[i, t] = 1;
            for (var m = 0; m < s.MarkerPositions.Length; m++) { mpos[i, m] = s.MarkerPositions[m]; mmask[i, m] = true; }
            qtype[i] = 0; // choice
        }
        using var outputs = session.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("input_ids", ids),
            NamedOnnxValue.CreateFromTensor("attention_mask", att),
            NamedOnnxValue.CreateFromTensor("marker_pos", mpos),
            NamedOnnxValue.CreateFromTensor("marker_mask", mmask),
            NamedOnnxValue.CreateFromTensor("qtype", qtype),
        });
        var logits = outputs.First(o => o.Name == "logits").AsTensor<float>();
        var result = new List<double[]>(n);
        for (var i = 0; i < n; i++)
        {
            var count = requests[i].Options.Count;
            var t = Temperature(count);
            var z = new double[count];
            for (var j = 0; j < count; j++) z[j] = logits[i, j] / t;
            result.Add(Softmax(z));
        }
        return result;
    }

    /// <summary>The checkpoint's fitted temperature for a choice with this many options, clamped exactly as Laya does.</summary>
    internal double Temperature(int options)
    {
        var bucket = "choice:" + (options <= 2 ? "2" : options <= 5 ? "3-5" : options <= 10 ? "6-10" : "11+");
        double raw = _cfg.TemperatureByOptions.TryGetValue(bucket, out var byOptions) ? byOptions : _cfg.Temperature[0];
        return Calibration.ClampTemperature((float)raw, 0.5f, 5.0f);
    }

    private static double[] Softmax(double[] z)
    {
        var max = z.Max();
        var e = z.Select(v => Math.Exp(v - max)).ToArray();
        var sum = e.Sum();
        return e.Select(v => v / sum).ToArray();
    }

    private IReadOnlyList<Decision> DecideManaged(IReadOnlyList<DecisionRequest> requests)
    {
        var list = new List<Decision>();
        foreach (var r in requests)
        {
            var sw = Stopwatch.StartNew();
            DecisionResult res;
            lock (_managedGate) res = _managed!.SystemOne(r.State, new QuestionSet().Add("action", Question(r)));
            var answer = res["action"];
            var probs = r.Options.Select(o => answer.ProbabilityOf(o.Name)).ToArray();
            list.Add(ToDecision(r, probs, "laya (managed)", sw.ElapsedMilliseconds));
        }
        return list;
    }

    private static Decision ToDecision(DecisionRequest r, double[] probs, string engine, long ms)
    {
        var best = 0;
        for (var i = 1; i < probs.Length; i++) if (probs[i] > probs[best]) best = i;
        return new Decision(r.Options[best].Name, r.Options.Select((o, i) => (o.Name, probs[i])).ToDictionary(x => x.Name, x => x.Item2),
            probs[best], engine, ms);
    }

    public void Dispose()
    {
        _fast?.Dispose();
        _exact?.Dispose();
        _managed?.Dispose();
    }
}
