using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeSkydive.Board;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Remote;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Tests;

/// <summary>A pretend NVIDIA: answers per URL and per model, and remembers every request.</summary>
internal sealed class FakeNvidia : HttpMessageHandler
{
    public ConcurrentQueue<(string Url, JsonNode? Body)> Requests { get; } = new();
    public List<string> Catalog { get; } = new() { "meta/llama-3.2-11b-vision-instruct", "qwen/qwen2.5-vl-72b-instruct", "nvidia/nv-embedqa-e5-v5" };
    /// <summary>Chat replies by model id (or "*"): each call takes the next one, the last repeats.</summary>
    public Dictionary<string, Queue<string>> Replies { get; } = new();
    public Func<JsonNode?, (HttpStatusCode, string)>? Ocr;
    public int ThrottleFirst;

    public void Reply(string model, params string[] texts) => Replies[model] = new Queue<string>(texts);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        var url = request.RequestUri!.ToString();
        Requests.Enqueue((url, body));
        if (ThrottleFirst > 0) { ThrottleFirst--; return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") }; }
        if (url.EndsWith("/models"))
            return Json(new JsonObject { ["data"] = new JsonArray(Catalog.Select(c => (JsonNode)new JsonObject { ["id"] = c }).ToArray()) });
        if (url.Contains("/cv/"))
        {
            var (code, text) = Ocr?.Invoke(body) ?? (HttpStatusCode.NotFound, "{\"detail\":\"not found\"}");
            return new HttpResponseMessage(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
        var model = body!["model"]!.GetValue<string>();
        var q = Replies.TryGetValue(model, out var mq) ? mq : Replies.TryGetValue("*", out var any) ? any : null;
        var reply = q is null ? "unsure" : q.Count > 1 ? q.Dequeue() : q.Peek();
        return Json(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply } }) });
    }

    private static HttpResponseMessage Json(JsonNode n) => new(HttpStatusCode.OK) { Content = new StringContent(n.ToJsonString(), Encoding.UTF8, "application/json") };

    public int ChatCalls => Requests.Count(r => r.Url.EndsWith("/chat/completions"));
}

public class NvidiaTests
{
    private static readonly ImageEncoder Encode = (bgr, w, h, png, q) => Encoding.ASCII.GetBytes($"{(png ? "png" : "jpg")} {w}x{h}");

    private static (RemoteVision Vision, FakeNvidia Fake) Make(bool share = true, Action<NvidiaOptions>? tweak = null)
    {
        var fake = new FakeNvidia();
        var o = new NvidiaOptions { ApiKey = "test", ShareScreen = share, RequestsPerMinute = 100 };
        tweak?.Invoke(o);
        return (new RemoteVision(o, new NvidiaClient(o, fake), Encode), fake);
    }

    [Fact]
    public async Task Each_role_gets_the_best_preferred_model_this_key_can_use_and_settings_override_it()
    {
        var (v, _) = Make();
        Assert.Equal("meta/llama-3.2-11b-vision-instruct", await v.ModelForAsync(RemoteVision.Describe, default)); // the best of this catalog
        Assert.Equal("qwen/qwen2.5-vl-72b-instruct", await v.ModelForAsync(RemoteVision.Locate, default));
        var (v2, _) = Make(tweak: o => o.Models = new() { [RemoteVision.Describe] = "nvidia/some-new-vl" });
        Assert.Equal("nvidia/some-new-vl", await v2.ModelForAsync(RemoteVision.Describe, default));
    }

    [Fact]
    public async Task Something_described_in_words_is_found_and_mapped_to_the_screen()
    {
        var (v, fake) = Make();
        fake.Reply("qwen/qwen2.5-vl-72b-instruct", "Here you go:\n```json\n{\"matches\":[{\"box\":[500,250,600,300],\"what\":\"door tag D-14\"}]}\n```");
        var screen = new FakeScreen(1600, 900);
        var finder = new Finder(screen, null, null, () => new RectPx(0, 0, 1600, 900)) { Remote = v };
        var hit = await finder.FindAsync(new Target { Looks = "the door tag nearest grid C4", Region = new[] { 0, 0, 1600, 900 } }, default);
        Assert.Equal(new RectPx(800, 225, 160, 45), hit.Bounds);
        // The image went to the locate model, downscaled to at most 1280 on its long side.
        var sent = fake.Requests.Last(r => r.Url.EndsWith("/chat/completions")).Body!;
        Assert.Equal("qwen/qwen2.5-vl-72b-instruct", sent["model"]!.GetValue<string>());
        var url = sent["messages"]![0]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>();
        Assert.Contains(Convert.ToBase64String(Encoding.ASCII.GetBytes("jpg 1280x720")), url);
    }

    [Fact]
    public void Boxes_in_pixels_or_upside_down_are_read_too()
    {
        var region = new RectPx(100, 100, 1000, 500);
        var pixels = RemoteVision.ParseBoxes("{\"matches\":[{\"box\":[1280,0,640,360]}]}", region, 1280, 640);
        Assert.Equal(new RectPx(600, 100, 500, 281), pixels[0].Box);
        Assert.Empty(RemoteVision.ParseBoxes("{\"matches\":[]}", region, 100, 100));
        Assert.Throws<RemoteException>(() => RemoteVision.ParseBoxes("I could not find it", region, 100, 100));
    }

    [Fact]
    public async Task Nothing_is_sent_when_screen_sharing_is_off()
    {
        var (v, fake) = Make(share: false);
        var finder = new Finder(new FakeScreen(), null, null, () => new RectPx(0, 0, 1600, 900)) { Remote = v };
        var ex = await Assert.ThrowsAsync<GestureException>(() => finder.FindAsync(new Target { Looks = "the OK button" }, default));
        Assert.Contains("share_screen", ex.Message);
        var eyes = new PerceptionHub();
        using var digester = new Digester(eyes, v, (_, _, _) => throw new InvalidOperationException("must not render"), () => new List<RectPx> { new(0, 0, 1600, 900) }, start: false);
        Assert.False(await digester.StepAsync(default));
        Assert.Empty(fake.Requests);
        Assert.Contains("share_screen", v.Status());
    }

    [Fact]
    public async Task Text_the_pcs_own_reader_misses_is_read_by_nvidias_ocr()
    {
        var (v, fake) = Make();
        fake.Ocr = _ => (HttpStatusCode.OK, """
            {"data":[{"index":0,"text_detections":[{"text_prediction":{"text":"FD30S","confidence":0.97},
              "bounding_box":{"points":[{"x":0.5,"y":0.5},{"x":0.6,"y":0.5},{"x":0.6,"y":0.55},{"x":0.5,"y":0.55}]}}]}]}
            """);
        var ocr = new FakeOcr(); // finds nothing
        var finder = new Finder(new FakeScreen(1600, 900), ocr, null, () => new RectPx(0, 0, 1600, 900)) { Remote = v };
        var hit = await finder.FindAsync(new Target { Text = "FD30S" }, default);
        Assert.InRange(hit.Center.X, 800, 960);
        Assert.InRange(hit.Center.Y, 450, 495);
        Assert.Contains(fake.Requests, r => r.Url.Contains("/cv/baidu/paddleocr"));
    }

    [Fact]
    public async Task Without_the_ocr_service_the_text_is_transcribed_by_a_vision_model()
    {
        var (v, fake) = Make();
        fake.Reply("meta/llama-3.2-11b-vision-instruct", "{\"lines\":[{\"text\":\"Base Constraint: Level 2\",\"box\":[100,100,400,150]}]}");
        var hits = await v.ReadAsync(new FakeScreen(1600, 900).Capture(new RectPx(0, 0, 1600, 900)), default);
        Assert.Equal("Base Constraint: Level 2", Assert.Single(hits).Text);
        Assert.Equal(new RectPx(160, 90, 480, 45), hits[0].Bounds);
    }

    [Fact]
    public async Task A_throttled_request_is_waited_out_once()
    {
        var (v, fake) = Make();
        fake.ThrottleFirst = 1;
        fake.Reply("*", "{\"answer\":\"yes\",\"why\":\"it says FD30S\"}");
        var (holds, why) = await v.CheckAsync("the door shows FD30S", new FakeScreen().Capture(new RectPx(0, 0, 100, 100)), default);
        Assert.True(holds);
        Assert.Contains("FD30S", why);
        Assert.Equal(1, v.Client.Stats.Throttled);
    }

    [Fact]
    public async Task Requests_never_exceed_the_per_minute_limit()
    {
        var fake = new FakeNvidia();
        var o = new NvidiaOptions { ApiKey = "k", ShareScreen = true, RequestsPerMinute = 2 };
        using var client = new NvidiaClient(o, fake);
        await client.ModelsAsync(default);
        await client.ModelsAsync(default);
        Assert.Equal(0, client.Budget);
        using var cts = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ModelsAsync(cts.Token));
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task A_looks_condition_waits_until_the_model_says_yes()
    {
        var (v, fake) = Make();
        fake.Reply("*", "{\"answer\":\"no\",\"why\":\"still FD60\"}", "{\"answer\":\"yes\",\"why\":\"now FD30S\"}");
        var eyes = new PerceptionHub { Finder = new Finder(new FakeScreen(1600, 900), null, null, () => new RectPx(0, 0, 1600, 900)) { Remote = v } };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await eyes.WaitAsync(new WatchCondition[] { new LooksCondition { Statement = "the door shows FD30S" } }, TimeSpan.FromSeconds(6));
        Assert.True(r.Met);
        Assert.True(fake.ChatCalls >= 2);
        Assert.True(sw.ElapsedMilliseconds >= 1400, "asked again too soon");
    }

    [Fact]
    public async Task Screen_changes_become_words_and_a_look_then_needs_no_image()
    {
        var (v, fake) = Make();
        fake.Reply("meta/llama-3.2-11b-vision-instruct", "#1: dialog \"Save changes?\" with buttons \"Yes\" \"No\" \"Cancel\"\nscreen: Revit with a save prompt");
        var eyes = new PerceptionHub();
        var t0 = DateTime.UtcNow;
        eyes.AddFrame(Frames.Make(1, t0));
        var renders = 0;
        ClipImage Render(ClipPlan plan, string fmt, int q) { Interlocked.Increment(ref renders); return new ClipImage(new byte[] { 0xFF, 0xD8 }, "image/jpeg"); }
        var monitors = () => new List<RectPx> { Frames.Screen };
        using var digester = new Digester(eyes, v, Render, monitors, start: false) { SettleFor = TimeSpan.Zero, MinGap = TimeSpan.Zero, KeepBudget = 0 };

        var backend = new FakeBackend();
        using var arbiter = new Arbiter(backend);
        var hand = arbiter.Acquire("hand").Id;
        using var board = new BoardScheduler(arbiter, eyes, new[] { hand }, new DirectOnlyDecider());
        var live = new LiveServices { Eyes = eyes, Board = board, Monitors = monitors, Render = Render, Remote = v, Digester = digester };
        var look = new LookState();
        await LiveApi.Handle(live, arbiter, LiveMethods.Look, new JsonObject(), look, default); // the first look always has an image
        var before = renders;

        await Task.Delay(20);
        eyes.AddFrame(Frames.Make(2, DateTime.UtcNow, (400, 200, 60, 30))); // a dialog appears
        Assert.True(await digester.StepAsync(default));
        var r = (LookResult)await LiveApi.Handle(live, arbiter, LiveMethods.Look, new JsonObject(), look, default);
        Assert.Equal("", r.ImageBase64);
        Assert.Contains("described in words", r.NoImage);
        Assert.Contains(r.Events, e => e.Kind == PerceptionEvent.Digest && e.Text.Contains("Save changes?"));
        Assert.Equal(before + 1, renders); // rendered once, for the describe model - not for the brain
        Assert.StartsWith("on: describe=meta/llama-3.2-11b-vision-instruct", v.Status());
        Assert.Equal(1, fake.ChatCalls); // one describe; the look itself sent nothing

        // Asking for the picture still gives it.
        eyes.AddFrame(Frames.Make(3, DateTime.UtcNow, (400, 200, 60, 30), (10, 10, 30, 30)));
        var always = (LookResult)await LiveApi.Handle(live, arbiter, LiveMethods.Look, new JsonObject { ["image"] = "always" }, look, default);
        Assert.NotEqual("", always.ImageBase64);
    }
}
