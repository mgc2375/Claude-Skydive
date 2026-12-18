using System.Text.Json;
using ClaudeSkydive.Board;

namespace ClaudeSkydive.LayaExport;

/// <summary>Judgments to check a model with (cases.json), asked the way the board asks them.</summary>
internal static class Cases
{
    public const string Instructions = "Which action carries out this judgment?";
    private const string None = "do nothing: the judgment does not call for any of these actions, or is unclear";

    private sealed record Case(string State, Dictionary<string, string> Options);

    public static List<DecisionRequest> Load(string path) =>
        JsonSerializer.Deserialize<List<Case>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
            .Select(c => new DecisionRequest("Judgment: " + c.State.Replace("Judgment: ", "").Trim(),
                c.Options.Where(o => o.Key != "none").Append(new("none", None)).Select(o => (o.Key, (string?)o.Value)).ToList()))
            .ToList();
}
