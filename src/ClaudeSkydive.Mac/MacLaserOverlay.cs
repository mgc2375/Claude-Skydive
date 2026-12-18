using System.Text.Json.Nodes;
using ClaudeSkydive.Host;
using ClaudeSkydive.Mac.Native;

namespace ClaudeSkydive.Mac;

/// <summary>The laser pointer on a Mac: drawn by libskydive in a click-through panel over the desktop.</summary>
internal sealed class MacLaserOverlay : ILaserOverlay
{
    public void Show(LaserFrame f)
    {
        var json = new JsonObject
        {
            ["dot"] = f.Dot is { } d ? new JsonArray(d.X, d.Y) : null,
            ["touch"] = f.Touch,
            ["trail"] = new JsonArray(f.Trail.Select(t => (JsonNode)new JsonArray(t.At.X, t.At.Y, Math.Round(t.Alpha, 3))).ToArray()),
            ["ink"] = new JsonArray(f.Ink.Select(i => (JsonNode)new JsonObject
            {
                ["a"] = Math.Round(i.Alpha, 3),
                ["p"] = new JsonArray(i.Points.Select(p => (JsonNode)new JsonArray(p.X, p.Y)).ToArray()),
            }).ToArray()),
        };
        Sd.sd_laser(json.ToJsonString());
    }
}
