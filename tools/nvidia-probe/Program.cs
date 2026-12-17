using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeSkydive;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Remote;

var dir = args.Length > 0 ? args[0] : ".";
var only = args.Length > 1 ? args[1].Split(',') : null;
var a = File.ReadAllBytes(Path.Combine(dir, "a.png"));
var b = File.ReadAllBytes(Path.Combine(dir, "b.png"));
var truth = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "truth.json")))!;
RectPx T(string k) { var r = truth[k]!.AsArray(); return new RectPx(r[0]!.GetValue<int>(), r[1]!.GetValue<int>(), r[2]!.GetValue<int>(), r[3]!.GetValue<int>()); }
var screen = new RectPx(0, 0, 1920, 1080);

var o = NvidiaOptions.Load();
o.ShareScreen = true;
o.ApiKey ??= "proxy-supplied";
o.RequestsPerMinute = 35;
o.TimeoutMs = 30_000;
using var client = new NvidiaClient(o);
var vision = new RemoteVision(o, client, (_, _, _, _, _) => throw new NotSupportedException());
var report = new StringBuilder();
var reportPath = Path.Combine(dir, "report.md");
void Say(string s) { Console.WriteLine(s); report.AppendLine(s); File.WriteAllText(reportPath, report.ToString()); }

var catalog = await client.ModelsAsync(default);
Say($"# NVIDIA probe {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC\n\n{catalog.Count} models on this key.\n");
// Every chat model that might take images; the ones that cannot simply fail their rows.
var notVision = new[] { "embed", "guard", "safety", "translate", "starcoder", "pii", "detector", "nvclip", "ising", "decision", "calibration", "riva", "decider" };
var visionish = catalog.Where(id => !notVision.Any(n => id.Contains(n, StringComparison.OrdinalIgnoreCase))).Distinct().ToList();
Say("Vision-capable candidates: " + string.Join(", ", visionish) + "\n");
if (only is not null) visionish = visionish.Where(m => only.Any(x => m.Contains(x, StringComparison.OrdinalIgnoreCase))).ToList();
// One cheap question each first: models that cannot see images are dropped after a single call.
var seeing = new List<string>();
foreach (var model in visionish)
{
    var sw0 = Stopwatch.StartNew();
    try
    {
        var (holds, why) = await vision.CheckAsync("a dialog is open", a, "image/png", default, model);
        Say($"- screen {model}: {(holds is null ? "unsure" : holds.Value ? "yes" : "no")} in {sw0.ElapsedMilliseconds} ms - {why}");
        if (holds is not null) seeing.Add(model);
    }
    catch (Exception ex) { Say($"- screen {model}: cannot ({ex.Message[..Math.Min(ex.Message.Length, 120)]})"); }
}
visionish = seeing;
Say("\nTaking images: " + string.Join(", ", seeing) + "\n");

var plan = new ClipPlan(screen, ScreenMapping.Fit(screen, 1920, 1080), 1920, 1080, Array.Empty<ClipCrop>());
var finds = new (string What, string Key)[]
{
    ("the Cancel button of the dialog", "cancel"),
    ("the door tag nearest the intersection of grid C and grid 4", "tagD14"),
    ("the yellow warning triangle", "warn"),
    ("the Fire Rating value in the properties panel", "fire"),
    ("the Door tool in the ribbon", "door"),
};
var checks = new (string Statement, byte[] Image, bool Expect)[]
{
    ("a dialog asks whether to save changes", a, true),
    ("the Fire Rating in the properties panel is FD60", a, false),
    ("the Fire Rating in the properties panel is FD60", b, true),
    ("a dialog is open", b, false),
};

Say("\n| model | describe ms | locate hits (of 5) | locate ms | checks right (of 4) | check ms |");
Say("|---|---|---|---|---|---|");
var details = new StringBuilder();
foreach (var model in visionish)
{
    long dMs = 0, lMs = 0, cMs = 0;
    int hits = 0, right = 0;
    string describe;
    var sw = Stopwatch.StartNew();
    try { describe = await vision.DescribeAsync(a, "image/png", plan, Array.Empty<PerceptionEvent>(), default, model); }
    catch (Exception ex) { describe = "FAILED: " + ex.Message; }
    dMs = sw.ElapsedMilliseconds;
    details.AppendLine($"\n## {model}\n\n### describe ({dMs} ms)\n```\n{describe}\n```\n### locate");
    foreach (var (what, key) in finds)
    {
        sw.Restart();
        string result;
        try
        {
            var found = await vision.LocateAsync(what, a, "image/png", 1920, 1080, screen, default, model);
            var t = T(key);
            var ok = found.Count > 0 && t.Contains(found[0].Center);
            if (ok) hits++;
            result = found.Count == 0 ? "not found" : $"{found[0].Bounds} centre {found[0].Center} {(ok ? "HIT" : $"miss (truth {t})")}";
        }
        catch (Exception ex) { result = "FAILED: " + ex.Message; }
        lMs += sw.ElapsedMilliseconds;
        details.AppendLine($"- {what}: {result} ({sw.ElapsedMilliseconds} ms)");
    }
    details.AppendLine("### check");
    foreach (var (statement, image, expect) in checks)
    {
        sw.Restart();
        string result;
        try
        {
            var (holds, why) = await vision.CheckAsync(statement, image, "image/png", default, model);
            var ok = holds == expect;
            if (ok) right++;
            result = $"{(holds is null ? "unsure" : holds.Value ? "yes" : "no")} {(ok ? "RIGHT" : "WRONG")} - {why}";
        }
        catch (Exception ex) { result = "FAILED: " + ex.Message; }
        cMs += sw.ElapsedMilliseconds;
        details.AppendLine($"- {statement} ({(image == a ? "a" : "b")}): {result} ({sw.ElapsedMilliseconds} ms)");
    }
    Say($"| {model} | {dMs} | {hits} | {lMs / finds.Length} | {right} | {cMs / checks.Length} |");
    File.WriteAllText(Path.Combine(dir, "details.md"), details.ToString());
}

// The OCR service (a separate host).
details.AppendLine("\n## OCR service");
foreach (var ocrModel in new[] { "baidu/paddleocr", "nvidia/nemotron-ocr-v1" })
{
    var sw = Stopwatch.StartNew();
    try
    {
        var lines = await client.OcrAsync(ocrModel, a, 1920, 1080, default);
        var all = string.Join(" | ", lines.Select(l => l.Text));
        details.AppendLine($"- {ocrModel}: {lines.Count} lines in {sw.ElapsedMilliseconds} ms; FD30S {(all.Contains("FD30S") ? "found" : "MISSING")}, " +
                           $"rotated REV C {(all.Contains("REV C", StringComparison.OrdinalIgnoreCase) ? "found" : "missing")}\n  {all[..Math.Min(all.Length, 600)]}");
    }
    catch (Exception ex) { details.AppendLine($"- {ocrModel}: FAILED {ex.Message}"); }
}
Say(details.ToString());
Say($"\nClient: {client.Stats}");
File.WriteAllText(reportPath, report.ToString());
