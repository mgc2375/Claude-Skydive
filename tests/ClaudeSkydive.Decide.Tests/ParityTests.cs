using System.Text.Json;
using ClaudeSkydive.Board;

namespace ClaudeSkydive.Decide.Tests;

public sealed class SkippableFactAttribute : FactAttribute
{
    public SkippableFactAttribute(params string[] env)
    {
        var missing = env.Where(e => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(e))).ToList();
        if (missing.Count > 0) Skip = $"set {string.Join(" and ", missing)} to run against the real model";
    }
}

public class ParityTests
{
    private sealed record Golden(string State, List<string[]> Options, string Choice, Dictionary<string, double> Probabilities);

    private static List<Golden> Load() =>
        JsonSerializer.Deserialize<List<Golden>>(File.ReadAllText("laya-golden.json"), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static IReadOnlyList<DecisionRequest> Requests(List<Golden> g) =>
        g.Select(x => new DecisionRequest(x.State, x.Options.Select(o => (o[0], (string?)o[1])).ToList())).ToList();

    private static string Checkpoint => Environment.GetEnvironmentVariable("LAYA_CHECKPOINT")!;
    private static string Onnx(string file) => Path.Combine(Environment.GetEnvironmentVariable("LAYA_ONNX_DIR")!, file);

    private static void AssertMatches(IReadOnlyList<Decision> got, List<Golden> golden, double tolerance)
    {
        for (var i = 0; i < golden.Count; i++)
        {
            Assert.Equal(golden[i].Choice, got[i].Choice);
            foreach (var (name, p) in golden[i].Probabilities)
                Assert.True(Math.Abs(got[i].Probabilities[name] - p) <= tolerance,
                    $"case {i} option {name}: native {got[i].Probabilities[name]:0.0000} vs original {p:0.0000}");
        }
    }

    [SkippableFact("LAYA_CHECKPOINT", "LAYA_ONNX_DIR")]
    public void The_exact_onnx_model_matches_the_original()
    {
        var golden = Load();
        using var d = new LayaDecider(new LayaOptions { CheckpointDirectory = Checkpoint, ExactModel = Onnx("laya.onnx"), UseGpu = false });
        AssertMatches(d.Decide(Requests(golden)), golden, 0.0006);
    }

    [SkippableFact("LAYA_CHECKPOINT")]
    public void The_managed_engine_matches_the_original()
    {
        var golden = Load();
        using var d = new LayaDecider(new LayaOptions { CheckpointDirectory = Checkpoint });
        AssertMatches(d.Decide(Requests(golden)), golden, 0.0006);
    }

    [SkippableFact("LAYA_CHECKPOINT", "LAYA_ONNX_DIR")]
    public void An_installed_int8_model_is_checked_on_this_cpu_and_never_changes_a_choice()
    {
        var golden = Load();
        using var d = new LayaDecider(new LayaOptions
        {
            CheckpointDirectory = Checkpoint, FastModel = Onnx("laya.int8.onnx"), ExactModel = Onnx("laya.onnx"), UseGpu = false,
        });
        Console.WriteLine($"fast path: {d.FastPathProblem ?? "checked and in use"} ({d.Name})");
        var got = d.Decide(Requests(golden));
        for (var i = 0; i < golden.Count; i++)
        {
            Assert.Equal(golden[i].Choice, got[i].Choice);
            // A fast answer is only kept when it is confident; anything else was decided by the exact model.
            Assert.True(got[i].Engine.Contains("fp32") || got[i].Confidence >= 0.85, $"case {i}: {got[i].Engine} at {got[i].Confidence}");
            if (got[i].Engine.Contains("fp32"))
                Assert.True(Math.Abs(got[i].Confidence - golden[i].Probabilities[golden[i].Choice]) < 0.0006);
        }
    }

    [SkippableFact("LAYA_CHECKPOINT", "LAYA_ONNX_DIR")]
    public void The_board_routes_judgments_with_the_native_model()
    {
        var golden = Load();
        using var d = new LayaDecider(new LayaOptions { CheckpointDirectory = Checkpoint, FastModel = Onnx("laya.int8.onnx"), ExactModel = Onnx("laya.onnx"), UseGpu = false });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var batch = d.Decide(Requests(golden));
        Console.WriteLine($"{golden.Count} decisions in one batch: {sw.ElapsedMilliseconds} ms ({string.Join(", ", batch.Select(b => b.Engine))})");
        Assert.Equal(golden.Select(g => g.Choice), batch.Select(b => b.Choice));
    }
}
