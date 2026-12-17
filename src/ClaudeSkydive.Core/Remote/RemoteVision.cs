using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Remote;

/// <summary>Encodes a BGR image (rows top to bottom) as PNG or JPEG; the platform supplies it.</summary>
public delegate byte[] ImageEncoder(byte[] bgr, int width, int height, bool png, int quality);

/// <summary>
/// The jobs NVIDIA's hosted vision models do for the system, each with its own model:
/// describe (screen changes in words), locate (find something by description), check (is a statement
/// about the screen true) and read (text the PC's own reader missed). Nothing is sent unless there is
/// a key and screen sharing is on.
/// </summary>
public sealed class RemoteVision
{
    public const string Describe = "describe", Locate = "locate", Check = "check", Read = "read";

    /// <summary>
    /// Preferences per role, best first; the first one this key can use wins. Overridden by nvidia.json "models".
    /// Measured 2026-12-17 on test screens (docs/nvidia-models.md): super-vl described exactly and found 5/5
    /// targets at about 1.4 s; bolt-e4b answered 4/4 checks at about 1.1 s but describes too tersely; qwen4
    /// matched super-vl but locates at 4.7 s. Older names stay as fallbacks for keys with other catalogs.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> Preferred = new Dictionary<string, string[]>
    {
        [Describe] = new[]
        {
            "nvidia/nemotron-3.5-super-vl-120b-a12b", "qwen/qwen4-35b-a3b", "thinkingmachines/inkling-2-mini",
            "nvidia/nemotron-nano-12b-v2-vl", "nvidia/llama-3.1-nemotron-nano-vl-8b-v1", "meta/llama-3.2-11b-vision-instruct",
        },
        [Locate] = new[]
        {
            "nvidia/nemotron-3.5-super-vl-120b-a12b", "qwen/qwen4-35b-a3b", "qwen/qwen2.5-vl-72b-instruct",
            "nvidia/nemotron-nano-12b-v2-vl", "meta/llama-3.2-90b-vision-instruct",
        },
        [Check] = new[]
        {
            "nvidia/nemotron-3.5-bolt-e4b", "nvidia/nemotron-3.5-super-vl-120b-a12b", "qwen/qwen4-35b-a3b",
            "nvidia/nemotron-nano-12b-v2-vl", "meta/llama-3.2-11b-vision-instruct",
        },
        // Vision services, not chat models (not in the chat catalog): tried in order. Measured: paddleocr read every
        // line right, rotated text included; nemotron-ocr-v1 misread several words; nemoretriever-ocr-v1 is retired (410).
        [Read] = new[] { "baidu/paddleocr", "nvidia/nemotron-ocr-v1" },
    };

    private readonly NvidiaOptions _o;
    private readonly NvidiaClient _client;
    private readonly ImageEncoder _encode;
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private IReadOnlyList<string>? _catalog;
    private readonly Dictionary<string, string> _chosen = new();
    private bool _ocrServiceMissing;
    private int _ocrNext;

    public RemoteVision(NvidiaOptions options, NvidiaClient client, ImageEncoder encode)
    {
        _o = options; _client = client; _encode = encode;
    }

    public NvidiaOptions Options => _o;
    public NvidiaClient Client => _client;
    /// <summary>A key and permission to send the screen.</summary>
    public bool CanSee => _o.HasKey && _o.ShareScreen;

    /// <summary>The model for a role: configured, else the first preferred one in this key's catalog.</summary>
    public async Task<string> ModelForAsync(string role, CancellationToken ct)
    {
        lock (_chosen) if (_chosen.TryGetValue(role, out var m)) return m;
        if (_o.Models is not null && _o.Models.TryGetValue(role, out var configured) && !string.IsNullOrWhiteSpace(configured))
            return Remember(role, configured.Trim());
        if (role == Read) return Preferred[Read][Math.Min(_ocrNext, Preferred[Read].Length - 1)];
        await _catalogGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_catalog is null)
            {
                try { _catalog = await _client.ModelsAsync(ct).ConfigureAwait(false); }
                catch (RemoteException) { _catalog = Array.Empty<string>(); } // no catalog: try the first preference
            }
        }
        finally { _catalogGate.Release(); }
        var have = new HashSet<string>(_catalog, StringComparer.OrdinalIgnoreCase);
        var pick = Preferred[role].FirstOrDefault(have.Contains)
                   ?? _catalog.FirstOrDefault(id => (id.Contains("-vl", StringComparison.OrdinalIgnoreCase) || id.Contains("vision", StringComparison.OrdinalIgnoreCase))
                                                    && !id.Contains("embed", StringComparison.OrdinalIgnoreCase))
                   ?? Preferred[role][0];
        return Remember(role, pick);
    }

    private string Remember(string role, string model) { lock (_chosen) _chosen[role] = model; return model; }

    public string Status()
    {
        if (!_o.HasKey) return "off (no NVIDIA API key)";
        if (!_o.ShareScreen) return "off (share_screen is false in nvidia.json: nothing is sent)";
        var s = _client.Stats;
        string models;
        lock (_chosen) models = _chosen.Count == 0 ? "models chosen on first use" : string.Join(", ", _chosen.Select(kv => $"{kv.Key}={kv.Value}"));
        return $"on: {models}; {s.Calls} calls, {s.Failures} failed, {s.Throttled} throttled, {s.AverageMs:0} ms average" +
               (s.LastError is null ? "" : $"; last error: {s.LastError}");
    }

    // ------------------------------------------------------------------ describe

    /// <summary>Screen changes in words, for a brain that will act without seeing the picture.</summary>
    public async Task<string> DescribeAsync(byte[] clip, string mime, ClipPlan plan, IReadOnlyList<PerceptionEvent> events, CancellationToken ct, string? model = null)
    {
        Ensure();
        var sb = new StringBuilder();
        sb.AppendLine("You describe a computer screen for an AI agent that operates it and will act on your words without seeing the image.");
        sb.AppendLine($"The top {plan.Base.ImageWidth}x{plan.Base.ImageHeight} pixels of the image are the whole screen, downscaled.");
        if (plan.Crops.Count > 0)
        {
            sb.AppendLine("Below it are sharp close-ups of what just changed, each captioned with its number:");
            foreach (var c in plan.Crops) sb.AppendLine($"  #{c.Index}: {c.Label}");
        }
        if (events.Count > 0)
        {
            sb.AppendLine("Events the system saw meanwhile:");
            foreach (var e in events.TakeLast(10)) sb.AppendLine($"  - {e.Text}");
        }
        sb.AppendLine("Reply with plain lines only:");
        sb.AppendLine(plan.Crops.Count > 0
            ? "  one line per close-up: \"#n: what it shows now\" - dialogs (title, message, every button), fields and values, selected items, errors, progress;"
            : "  up to 6 lines on what is on screen: windows, dialogs, fields and values, errors, progress;");
        sb.AppendLine("  then one line \"screen: the overall state\".");
        sb.AppendLine("Quote visible text exactly in double quotes. If you cannot read something, write unreadable; never guess. At most 12 lines.");
        model ??= await ModelForAsync(Describe, ct).ConfigureAwait(false);
        var text = await _client.ChatAsync(model, sb.ToString(), new[] { (clip, mime) }, 400, ct).ConfigureAwait(false);
        return Clean(text, 1500);
    }

    // ------------------------------------------------------------------ locate

    /// <summary>Where something described in words is, in the image's own screen region. Most confident first.</summary>
    public async Task<IReadOnlyList<TargetHit>> LocateAsync(string what, ScreenImage image, CancellationToken ct)
    {
        Ensure();
        var (jpeg, w, h) = Prepare(image, 1280, png: false);
        return await LocateAsync(what, jpeg, "image/jpeg", w, h, image.Region, ct).ConfigureAwait(false);
    }

    /// <summary>The same, for an image already encoded (w x h pixels) showing the given screen region.</summary>
    public async Task<IReadOnlyList<TargetHit>> LocateAsync(string what, byte[] data, string mime, int w, int h, RectPx region, CancellationToken ct, string? model = null)
    {
        Ensure();
        var prompt =
            $"Find this on the screenshot: {what}\n" +
            "Reply with JSON only, no other text: {\"matches\":[{\"box\":[x0,y0,x1,y1],\"what\":\"short label\"}]}\n" +
            "Coordinates are integers from 0 to 1000, relative to the image width and height, (0,0) at the top-left. " +
            "List the most likely match first. If it is not visible, reply {\"matches\":[]}.";
        model ??= await ModelForAsync(Locate, ct).ConfigureAwait(false);
        var reply = await _client.ChatAsync(model, prompt, new[] { (data, mime) }, 300, ct).ConfigureAwait(false);
        return ParseBoxes(reply, region, w, h).Select((b, i) => new TargetHit(b.Box, $"'{what}' ({b.Label})", 1.0 - i * 0.01)).ToList();
    }

    internal static List<(RectPx Box, string Label)> ParseBoxes(string reply, RectPx region, int sentW, int sentH)
    {
        var json = FirstJson(reply) ?? throw new RemoteException($"the locate model did not answer in JSON: {Clean(reply, 200)}");
        var list = new List<(RectPx, string)>();
        foreach (var m in json["matches"]?.AsArray() ?? new JsonArray())
        {
            var box = m?["box"]?.AsArray();
            if (box is null || box.Count != 4) continue;
            var v = box.Select(b => Num(b)).ToArray();
            if (v.Any(double.IsNaN)) continue;
            // Normalised 0-1000 as asked; some models answer in the sent image's pixels instead.
            var pixels = v.Any(x => x > 1000);
            double fx = pixels ? 1.0 / sentW : 1.0 / 1000, fy = pixels ? 1.0 / sentH : 1.0 / 1000;
            double x0 = Math.Clamp(Math.Min(v[0], v[2]) * fx, 0, 1), x1 = Math.Clamp(Math.Max(v[0], v[2]) * fx, 0, 1);
            double y0 = Math.Clamp(Math.Min(v[1], v[3]) * fy, 0, 1), y1 = Math.Clamp(Math.Max(v[1], v[3]) * fy, 0, 1);
            if (x1 - x0 < 0.001 || y1 - y0 < 0.001) continue;
            var r = new RectPx(region.X + (int)Math.Round(x0 * region.Width), region.Y + (int)Math.Round(y0 * region.Height),
                Math.Max(1, (int)Math.Round((x1 - x0) * region.Width)), Math.Max(1, (int)Math.Round((y1 - y0) * region.Height)));
            list.Add((r, m?["what"]?.GetValue<string>() ?? "match"));
        }
        return list;
    }

    // ------------------------------------------------------------------ check

    /// <summary>Is a statement about the screen true? Null = the model could not tell.</summary>
    public async Task<(bool? Holds, string Why)> CheckAsync(string statement, ScreenImage image, CancellationToken ct)
    {
        Ensure();
        var (jpeg, _, _) = Prepare(image, 1280, png: false);
        return await CheckAsync(statement, jpeg, "image/jpeg", ct).ConfigureAwait(false);
    }

    public async Task<(bool? Holds, string Why)> CheckAsync(string statement, byte[] data, string mime, CancellationToken ct, string? model = null)
    {
        Ensure();
        var prompt =
            $"Is this true of the screenshot? \"{statement}\"\n" +
            "Reply with JSON only: {\"answer\":\"yes\"|\"no\"|\"unsure\",\"why\":\"one short sentence quoting what you see\"}";
        model ??= await ModelForAsync(Check, ct).ConfigureAwait(false);
        var reply = await _client.ChatAsync(model, prompt, new[] { (data, mime) }, 150, ct).ConfigureAwait(false);
        var json = FirstJson(reply);
        var answer = (json?["answer"]?.GetValue<string>() ?? Regex.Match(reply, @"\b(yes|no|unsure)\b", RegexOptions.IgnoreCase).Value).Trim().ToLowerInvariant();
        var why = json?["why"]?.GetValue<string>() ?? Clean(reply, 200);
        return (answer switch { "yes" => true, "no" => false, _ => null }, why);
    }

    // ------------------------------------------------------------------ read

    /// <summary>Text with boxes, by NVIDIA's OCR service; if that service is unavailable, by the describe model transcribing.</summary>
    public async Task<IReadOnlyList<TextHit>> ReadAsync(ScreenImage image, CancellationToken ct)
    {
        Ensure();
        var (png, w, h) = Prepare(image, 2048, png: true);
        var configuredRead = _o.Models is not null && _o.Models.TryGetValue(Read, out var cr) && !string.IsNullOrWhiteSpace(cr) ? cr.Trim() : null;
        while (!_ocrServiceMissing)
        {
            var model = configuredRead ?? await ModelForAsync(Read, ct).ConfigureAwait(false);
            try
            {
                var lines = await _client.OcrAsync(model, png, w, h, ct).ConfigureAwait(false);
                Remember(Read, model);
                double sx = (double)image.Width / w, sy = (double)image.Height / h;
                return lines.Select(l => new TextHit(l.Text, new RectPx(image.Region.X + (int)(l.Box.X * sx), image.Region.Y + (int)(l.Box.Y * sy),
                    Math.Max(1, (int)(l.Box.Width * sx)), Math.Max(1, (int)(l.Box.Height * sy))))).ToList();
            }
            catch (RemoteException ex) when (ex.Message.Contains(" 404 ") || ex.Message.Contains(" 403 ") || ex.Message.Contains(" 410 "))
            {
                // Not on this key, or retired (nemoretriever-ocr-v1 ended 2026-05-18): the next service, then a chat model.
                if (configuredRead is not null || ++_ocrNext >= Preferred[Read].Length) _ocrServiceMissing = true;
            }
        }
        var prompt =
            "Transcribe every line of text in the image. Reply with JSON only: " +
            "{\"lines\":[{\"text\":\"exact text\",\"box\":[x0,y0,x1,y1]}]} with box coordinates as integers 0-1000 relative to the image, (0,0) top-left.";
        var vlm = await ModelForAsync(Describe, ct).ConfigureAwait(false);
        var (jpeg, jw, jh) = Prepare(image, 1600, png: false);
        var reply = await _client.ChatAsync(vlm, prompt, new[] { (jpeg, "image/jpeg") }, 1200, ct).ConfigureAwait(false);
        var json = FirstJson(reply) ?? throw new RemoteException($"the transcription was not JSON: {Clean(reply, 200)}");
        var hits = new List<TextHit>();
        foreach (var l in json["lines"]?.AsArray() ?? new JsonArray())
        {
            var text = l?["text"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(text)) continue;
            var box = ParseBoxes(new JsonObject { ["matches"] = new JsonArray { new JsonObject { ["box"] = l!["box"]?.DeepClone() } } }.ToJsonString(), image.Region, jw, jh);
            hits.Add(new TextHit(text.Trim(), box.Count > 0 ? box[0].Box : image.Region));
        }
        return hits;
    }

    // ------------------------------------------------------------------ helpers

    private void Ensure()
    {
        if (!_o.HasKey) throw new RemoteException("no NVIDIA API key.");
        if (!_o.ShareScreen) throw new RemoteException("share_screen is off in nvidia.json, so the screen is never sent.");
    }

    /// <summary>The image scaled so its longer side is at most maxSide, encoded.</summary>
    private (byte[] Data, int W, int H) Prepare(ScreenImage image, int maxSide, bool png)
    {
        var (bgr, w, h) = ImageOps.Fit(image.Bgr, image.Width, image.Height, maxSide);
        return (_encode(bgr, w, h, png, 85), w, h);
    }

    internal static JsonNode? FirstJson(string reply)
    {
        var start = reply.IndexOf('{');
        while (start >= 0)
        {
            var depth = 0;
            var inString = false;
            for (var i = start; i < reply.Length; i++)
            {
                var c = reply[i];
                if (c == '"' && (i == 0 || reply[i - 1] != '\\')) inString = !inString;
                if (inString) continue;
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0)
                {
                    try { return JsonNode.Parse(reply[start..(i + 1)]); }
                    catch (System.Text.Json.JsonException) { break; }
                }
            }
            start = reply.IndexOf('{', start + 1);
        }
        return null;
    }

    private static double Num(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
        _ => double.NaN,
    };

    private static string Clean(string s, int max)
    {
        s = Regex.Replace(s, "<think>.*?</think>", "", RegexOptions.Singleline).Trim(); // reasoning models
        return s.Length <= max ? s : s[..max] + "...";
    }
}

/// <summary>Plain image operations the core needs (no codec): scaling down by area averaging.</summary>
public static class ImageOps
{
    public static (byte[] Bgr, int W, int H) Fit(byte[] bgr, int w, int h, int maxSide)
    {
        var scale = Math.Max(w, h) / (double)maxSide;
        if (scale <= 1) return (bgr, w, h);
        int ow = Math.Max(1, (int)Math.Round(w / scale)), oh = Math.Max(1, (int)Math.Round(h / scale));
        var o = new byte[ow * oh * 3];
        for (var y = 0; y < oh; y++)
        {
            int y0 = y * h / oh, y1 = Math.Max(y0 + 1, (y + 1) * h / oh);
            for (var x = 0; x < ow; x++)
            {
                int x0 = x * w / ow, x1 = Math.Max(x0 + 1, (x + 1) * w / ow);
                int b = 0, g = 0, r = 0, n = 0;
                for (var sy = y0; sy < y1; sy++)
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var i = (sy * w + sx) * 3;
                        b += bgr[i]; g += bgr[i + 1]; r += bgr[i + 2]; n++;
                    }
                var d = (y * ow + x) * 3;
                o[d] = (byte)(b / n); o[d + 1] = (byte)(g / n); o[d + 2] = (byte)(r / n);
            }
        }
        return (o, ow, oh);
    }
}
