using System.Security.Cryptography;
using System.Text.Json;
using ClaudeSkydive.Board;
using ClaudeSkydive.Decide;
using ClaudeSkydive.LayaExport;
using Laya.Io;

// laya-export onnx   --out DIR [--checkpoint DIR] [--cases FILE]     the checkpoint as laya.onnx + manifest.json
// laya-export golden --out FILE [--checkpoint DIR] [--cases FILE]    reference answers for the parity tests
// laya-export rows   decisions.jsonl rows.jsonl                      the learning log as training rows
// laya-export checkpoint                                             where the checkpoint is
// With no --checkpoint, the published one is downloaded (about 843 MB, kept in Laya's cache).
const string Repo = "convaiinnovations/laya";

string? Arg(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

async Task<string> Checkpoint() => Arg("--checkpoint") ?? await new HuggingFaceDownloader().SnapshotAsync(Repo, include: HuggingFaceDownloader.CheckpointFilter(null));
string CasesFile() => Arg("--cases") ?? Path.Combine("tools", "laya-export", "cases.json");

switch (args.FirstOrDefault())
{
    case "checkpoint":
        Console.WriteLine(await Checkpoint());
        return 0;
    case "onnx" when Arg("--out") is { } folder:
    {
        var checkpoint = await Checkpoint();
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, "laya.onnx");
        var draft = final + ".part"; // only a model that passed gets the real name
        LayaGraph.Write(checkpoint, draft);

        // Every answer must be the reference engine's, one at a time and as a padded batch.
        var cases = Cases.Load(CasesFile());
        IReadOnlyList<Decision> expected, batch, single;
        using (var reference = new LayaDecider(new LayaOptions { CheckpointDirectory = checkpoint })) expected = reference.Decide(cases);
        using (var exported = new LayaDecider(new LayaOptions { CheckpointDirectory = checkpoint, ExactModel = draft, UseGpu = false }))
        {
            batch = exported.Decide(cases);
            single = cases.Select(c => exported.Decide(new[] { c })[0]).ToList();
        }
        var same = cases.Where((_, i) => batch[i].Choice == expected[i].Choice && single[i].Choice == expected[i].Choice).Count();
        var drift = cases.Select((_, i) => expected[i].Probabilities.Max(p =>
            Math.Max(Math.Abs(batch[i].Probabilities[p.Key] - p.Value), Math.Abs(single[i].Probabilities[p.Key] - p.Value)))).Max();
        Console.Error.WriteLine($"{same} of {cases.Count} choices the same, probabilities within {drift:0.000000}");
        if (same != cases.Count || !(drift <= 0.002))
        {
            File.Delete(draft);
            Console.Error.WriteLine("The exported model does not match the reference engine; not writing it.");
            return 1;
        }
        File.Move(draft, final, overwrite: true);
        string hash;
        using (var f = File.OpenRead(final)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f));
        var manifest = JsonSerializer.Serialize(new
        {
            checkpoint = Repo,
            revision = Path.GetFileName(Path.TrimEndingDirectorySeparator(checkpoint)),
            laya_version = typeof(Laya.Agent).Assembly.GetName().Version?.ToString(),
            files = new Dictionary<string, string> { ["laya.onnx"] = hash },
            parity = new { fp32 = new { same_choice = same, cases = cases.Count, max_prob_diff = Math.Round(drift, 6) } },
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(folder, "manifest.json"), manifest);
        Console.WriteLine(manifest);
        return 0;
    }
    case "golden" when Arg("--out") is { } file:
    {
        var cases = Cases.Load(CasesFile());
        using var reference = new LayaDecider(new LayaOptions { CheckpointDirectory = await Checkpoint() });
        var answers = reference.Decide(cases);
        File.WriteAllText(file, JsonSerializer.Serialize(cases.Select((c, i) => new
        {
            state = c.State, options = c.Options.Select(o => new[] { o.Name, o.Description }), choice = answers[i].Choice, probabilities = answers[i].Probabilities,
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    case "rows" when args.Length == 3:
    {
        using var rows = new StreamWriter(args[2]);
        var (kept, decisions) = TrainingRows.Convert(File.ReadLines(args[1]), rows);
        Console.WriteLine($"{kept} training row(s) from {decisions} decision(s)");
        return 0;
    }
    default:
        Console.Error.WriteLine("usage: laya-export onnx --out DIR | golden --out FILE | rows decisions.jsonl rows.jsonl | checkpoint   [--checkpoint DIR] [--cases FILE]");
        return 2;
}
