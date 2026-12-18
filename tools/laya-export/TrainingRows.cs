using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.LayaExport;

/// <summary>
/// The daemon's learning log as training rows for fine-tuning Laya on this PC's own work. A decision
/// becomes a row when its job ended "done" with the option the model chose (the choice worked) or
/// "skipped" with "none" (doing nothing was right). The shape is that of Laya's own typed questions;
/// check it against laya.train's input format before training: that was not verified.
/// </summary>
internal static class TrainingRows
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static (int Rows, int Decisions) Convert(IEnumerable<string> log, TextWriter rows)
    {
        var jobs = new List<string>();
        Dictionary<string, JsonNode> decisions = new(), outcomes = new();
        foreach (var line in log.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var row = JsonNode.Parse(line)!;
            var job = (string)row["job"]!;
            if (row["outcome"] is not null) outcomes[job] = row;
            else if (row["choice"] is not null)
            {
                if (!decisions.ContainsKey(job)) jobs.Add(job);
                decisions[job] = row;
            }
        }
        var kept = 0;
        foreach (var job in jobs)
        {
            var d = decisions[job];
            var choice = (string)d["choice"]!;
            if (!outcomes.TryGetValue(job, out var o)) continue;
            var ended = (string?)o["outcome"];
            if (!(ended == "done" && (string?)o["chosen"] == choice) && !(ended == "skipped" && choice == "none")) continue;
            var criteria = new JsonObject();
            foreach (var option in d["options"]!.AsArray()) criteria[(string)option!["name"]!] = (string?)option["description"] ?? "";
            rows.Write(new JsonObject
            {
                ["state"] = d["state"]!.DeepClone(),
                ["question"] = new JsonObject { ["type"] = "choice", ["instructions"] = Cases.Instructions, ["criteria"] = criteria },
                ["label"] = choice,
            }.ToJsonString(Plain) + "\n");
            kept++;
        }
        return (kept, decisions.Count);
    }
}
