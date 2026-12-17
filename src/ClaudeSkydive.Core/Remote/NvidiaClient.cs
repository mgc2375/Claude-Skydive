using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSkydive.Remote;

/// <summary>What the client has done, for the state file and look headers.</summary>
public sealed record RemoteStats(int Calls, int Failures, int Throttled, double AverageMs, string? LastError);

public sealed class RemoteException : Exception
{
    public RemoteException(string message) : base(message) { }
}

/// <summary>
/// NVIDIA's hosted models over HTTPS. Requests are spaced to stay under the free tier's per-minute
/// limit, a 429 is waited out once, and every failure says what happened (no silent fallbacks here:
/// the callers decide what to do without the answer).
/// </summary>
public sealed class NvidiaClient : IDisposable
{
    private readonly NvidiaOptions _o;
    private readonly HttpClient _http;
    private readonly Queue<DateTime> _sent = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _calls, _failures, _throttled;
    private double _totalMs;
    private string? _lastError;
    /// <summary>Models that refused the "thinking off" switch: asked without it from then on.</summary>
    private readonly HashSet<string> _noThinkingSwitch = new(StringComparer.OrdinalIgnoreCase);

    public NvidiaClient(NvidiaOptions o, HttpMessageHandler? handler = null)
    {
        _o = o;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, o.TimeoutMs));
        if (o.HasKey) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", o.ApiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public RemoteStats Stats => new(_calls, _failures, _throttled, _calls == 0 ? 0 : _totalMs / _calls, _lastError);

    /// <summary>The model ids this key can use.</summary>
    public async Task<IReadOnlyList<string>> ModelsAsync(CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Get, $"{_o.BaseUrl}/models", null, ct).ConfigureAwait(false);
        return json["data"]?.AsArray().Select(m => m?["id"]?.GetValue<string>()).Where(id => id is not null).Select(id => id!).ToList()
               ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    /// <summary>One chat turn with images (JPEG/PNG bytes); the reply's text.</summary>
    public async Task<string> ChatAsync(string model, string prompt, IReadOnlyList<(byte[] Data, string Mime)> images, int maxTokens, CancellationToken ct)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = prompt } };
        foreach (var (data, mime) in images)
            content.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{Convert.ToBase64String(data)}" },
            });
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } },
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.1, // no top_p: some models fix it and refuse any value (kimi-k3.1-pro)
            ["stream"] = false,
        };
        // Reasoning models otherwise spend the whole answer budget thinking (measured: 314 of 345 tokens
        // on a yes/no question) and return nothing. Off where the model supports the switch.
        bool switched;
        lock (_noThinkingSwitch) switched = !_noThinkingSwitch.Contains(model);
        if (switched) body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        JsonNode json;
        try { json = await SendAsync(HttpMethod.Post, $"{_o.BaseUrl}/chat/completions", body, ct).ConfigureAwait(false); }
        catch (RemoteException ex) when (switched && (ex.Message.Contains(" 400 ") || ex.Message.Contains(" 422 ")))
        {
            lock (_noThinkingSwitch) _noThinkingSwitch.Add(model);
            body.Remove("chat_template_kwargs");
            body["max_tokens"] = Math.Max(maxTokens, 1024); // room to think and still answer
            json = await SendAsync(HttpMethod.Post, $"{_o.BaseUrl}/chat/completions", body, ct).ConfigureAwait(false);
        }
        var message = json["choices"]?[0]?["message"];
        var text = message?["content"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonArray parts => string.Concat(parts.Select(p => p?["text"]?.GetValue<string>() ?? "")),
            _ => null,
        };
        return text?.Trim() ?? throw new RemoteException($"{model} gave no answer.");
    }

    /// <summary>NVIDIA's OCR service on one image: lines of text with boxes in that image's pixels.</summary>
    public async Task<IReadOnlyList<(string Text, RectPx Box, double Confidence)>> OcrAsync(string model, byte[] png, int width, int height, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["input"] = new JsonArray { new JsonObject { ["type"] = "image_url", ["url"] = $"data:image/png;base64,{Convert.ToBase64String(png)}" } },
        };
        var json = await SendAsync(HttpMethod.Post, $"{_o.CvUrl}/{model}", body, ct).ConfigureAwait(false);
        return OcrParse.Lines(json, width, height);
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        if (!_o.HasKey) throw new RemoteException("no NVIDIA API key (set NVIDIA_API_KEY or api_key in nvidia.json).");
        for (var attempt = 0; ; attempt++)
        {
            await WaitForTurnAsync(ct).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            Interlocked.Increment(ref _calls);
            try
            {
                using var req = new HttpRequestMessage(method, url);
                if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
                var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                lock (_sent) _totalMs += sw.Elapsed.TotalMilliseconds;
                // Rate-limited, or the model's queue is full (503): wait once, then give the caller the error.
                if ((res.StatusCode == HttpStatusCode.TooManyRequests || res.StatusCode == HttpStatusCode.ServiceUnavailable) && attempt == 0)
                {
                    Interlocked.Increment(ref _throttled);
                    var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                    await Task.Delay(wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait, ct).ConfigureAwait(false);
                    continue;
                }
                if (!res.IsSuccessStatusCode)
                    throw new RemoteException($"NVIDIA answered {(int)res.StatusCode} {res.ReasonPhrase}: {Short(text)}");
                return JsonNode.Parse(text) ?? throw new RemoteException("NVIDIA sent an empty answer.");
            }
            catch (Exception ex) when (ex is RemoteException or HttpRequestException or TaskCanceledException or JsonException)
            {
                if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
                Interlocked.Increment(ref _failures);
                _lastError = ex is TaskCanceledException ? $"no answer within {_o.TimeoutMs} ms" : ex.Message;
                throw ex as RemoteException ?? new RemoteException(_lastError);
            }
        }
    }

    /// <summary>At most RequestsPerMinute in any minute: wait for the oldest to age out.</summary>
    private async Task WaitForTurnAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_sent)
                {
                    var now = DateTime.UtcNow;
                    while (_sent.Count > 0 && now - _sent.Peek() >= TimeSpan.FromMinutes(1)) _sent.Dequeue();
                    if (_sent.Count < Math.Max(1, _o.RequestsPerMinute)) { _sent.Enqueue(now); return; }
                    wait = TimeSpan.FromMinutes(1) - (now - _sent.Peek()) + TimeSpan.FromMilliseconds(10);
                }
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>How many requests are left in the current minute (callers skip optional work when it is low).</summary>
    public int Budget
    {
        get
        {
            lock (_sent)
            {
                var now = DateTime.UtcNow;
                return Math.Max(0, _o.RequestsPerMinute - _sent.Count(t => now - t < TimeSpan.FromMinutes(1)));
            }
        }
    }

    private static string Short(string s) => s.Length <= 300 ? s : s[..300] + "...";

    public void Dispose() => _http.Dispose();
}

/// <summary>NVIDIA's OCR answers, read defensively: the service's field names have changed between versions.</summary>
internal static class OcrParse
{
    public static IReadOnlyList<(string Text, RectPx Box, double Confidence)> Lines(JsonNode json, int width, int height)
    {
        var lines = new List<(string, RectPx, double)>();
        foreach (var item in json["data"]?.AsArray() ?? new JsonArray())
        {
            var detections = item?["text_detections"]?.AsArray() ?? item?["detections"]?.AsArray() ?? new JsonArray();
            foreach (var d in detections)
            {
                var text = d?["text_prediction"]?["text"]?.GetValue<string>() ?? d?["text"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(text)) continue;
                var conf = d?["text_prediction"]?["confidence"]?.GetValue<double>() ?? d?["confidence"]?.GetValue<double>() ?? 1.0;
                var pts = (d?["bounding_box"]?["points"] ?? d?["points"])?.AsArray();
                if (pts is null || pts.Count == 0) continue;
                var xs = pts.Select(p => p!["x"]!.GetValue<double>()).ToList();
                var ys = pts.Select(p => p!["y"]!.GetValue<double>()).ToList();
                // Points come normalised (0-1) in current versions; pixel values in some older ones.
                var normalised = xs.All(x => x <= 1.5) && ys.All(y => y <= 1.5);
                double sx = normalised ? width : 1, sy = normalised ? height : 1;
                int x0 = (int)Math.Round(xs.Min() * sx), y0 = (int)Math.Round(ys.Min() * sy);
                int x1 = (int)Math.Round(xs.Max() * sx), y1 = (int)Math.Round(ys.Max() * sy);
                lines.Add((text.Trim(), new RectPx(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0)), conf));
            }
        }
        return lines;
    }
}
