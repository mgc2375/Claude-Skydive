using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeSkydive.Access;
using ClaudeSkydive.Direct;
using ClaudeSkydive.Mac.Native;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Mac;

/// <summary>
/// skydived --selftest on a Mac: opens a small window (label, button, two fields, slider) and checks,
/// in about 15 seconds, everything only a Mac can show. Leave the mouse alone while it runs.
/// </summary>
internal static class MacSelfTest
{
    private sealed record Box(int X, int Y, int W, int H)
    {
        public int Cx => X + W / 2;
        public int Cy => Y + H / 2;
        public RectPx Rect => new(X, Y, W, H);
    }

    public static int Run()
    {
        var lines = new List<string>();
        var failures = 0;
        void Report(bool ok, string what, string detail)
        {
            if (!ok) failures++;
            var line = $"{(ok ? "PASS" : "FAIL")}  {what}: {detail}";
            lines.Add(line);
            Console.WriteLine(line);
        }

        var checks = new Thread(() =>
        {
            try { Checks(Report); }
            catch (Exception ex) { Report(false, "self test", ex.ToString()); }
            finally { Sd.sd_stop(); }
        }) { IsBackground = true, Name = "self test" };
        checks.Start();
        Sd.sd_run(); // the window lives on the main thread
        checks.Join(TimeSpan.FromSeconds(5));

        var summary = failures == 0 ? "All checks passed." : $"{failures} check(s) failed.";
        Console.WriteLine(summary);
        try
        {
            Directory.CreateDirectory(DaemonInfo.Directory);
            File.WriteAllText(Path.Combine(DaemonInfo.Directory, "selftest.txt"), string.Join(Environment.NewLine, lines.Append(summary)) + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
        return failures == 0 ? 0 : 1;
    }

    private static void Checks(Action<bool, string, string> report)
    {
        Thread.Sleep(500);
        var ax = Sd.sd_ax_trusted(0) == 1;
        var screen = Sd.sd_screen_access(0) == 1;
        report(ax, "accessibility permission", ax ? "granted" : "missing: System Settings > Privacy & Security > Accessibility, add this app, then run again");
        report(screen, "screen recording permission", screen ? "granted" : "missing: System Settings > Privacy & Security > Screen Recording, add this app, then run again");

        Sd.sd_test_window();
        Thread.Sleep(800);
        JsonNode State() => JsonNode.Parse(Sd.TestState() ?? "{}")!;
        Box B(JsonNode s, string n) { var r = s[n]!["rect"]!.AsArray(); return new Box(r[0]!.GetValue<int>(), r[1]!.GetValue<int>(), r[2]!.GetValue<int>(), r[3]!.GetValue<int>()); }
        var state = State();
        int pid = state["pid"]!.GetValue<int>();
        long window = state["window"]!.GetValue<long>();
        var app = new AppTarget(pid, "self test", window);
        var events = new MacAppEvents();
        var t1 = B(state, "t1");
        var t2 = B(state, "t2");
        var button = B(state, "button");
        report(true, "test window", $"window {window} in process {pid}");

        // 1. Straight into the app, no shared cursor: click the first field, type into it.
        var before = Cursor();
        events.Mouse(app, AppMouse.Down, new PointPx(t1.Cx, t1.Cy), MouseButton.Left, 1, AppMods.None);
        events.Mouse(app, AppMouse.Up, new PointPx(t1.Cx, t1.Cy), MouseButton.Left, 1, AppMods.None);
        Thread.Sleep(200);
        events.Text(app, "alpha 123");
        Thread.Sleep(500);
        state = State();
        var typed = state["t1"]!["text"]!.GetValue<string>();
        report(typed == "alpha 123", "typing straight into the app", $"field holds '{typed}'; real cursor {(Cursor() == before ? "did not move" : "MOVED")}");

        // 2. Two hands at once: one types through the app's event queue while the other sets a field
        //    and presses the button through accessibility.
        var access = new AccessInput(new MacAccessibility());
        var pressesBefore = state["button"]!["presses"]!.GetValue<int>();
        var sw = Stopwatch.StartNew();
        string? accessError = null;
        var a = Task.Run(() => events.Text(app, " bravo"));
        var b = Task.Run(async () =>
        {
            try
            {
                await access.RunAsync(new UiGesture { X = t2.Cx, Y = t2.Cy, Action = UiAction.SetValue, Value = "set by accessibility" }, default);
                await access.RunAsync(new UiGesture { Element = new UiQuery { Name = "Press me", Role = "button" } }, default);
            }
            catch (Exception ex) { accessError = ex.GetBaseException().Message; }
        });
        Task.WaitAll(a, b);
        var together = sw.ElapsedMilliseconds;
        Thread.Sleep(500);
        state = State();
        var s1 = state["t1"]!["text"]!.GetValue<string>();
        var s2 = state["t2"]!["text"]!.GetValue<string>();
        var pressed = state["button"]!["presses"]!.GetValue<int>() == pressesBefore + 1;
        report(accessError is null && s2 == "set by accessibility" && pressed, "accessibility layer",
            accessError ?? $"field set: '{s2}', button pressed: {pressed}");
        report(s1 == "alpha 123 bravo" && s2 == "set by accessibility", "two hands at once, same window", $"'{s1}' and '{s2}' in {together} ms");

        // 3. The real cursor still works (it takes turns).
        var real = new MacRealInput(2);
        using (var arbiter = new Arbiter(real))
        {
            var c = arbiter.Acquire("selftest").Id;
            pressesBefore = state["button"]!["presses"]!.GetValue<int>();
            arbiter.RunAsync(c, new ClickGesture { X = button.Cx, Y = button.Cy }).Wait();
        }
        Thread.Sleep(400);
        state = State();
        report(state["button"]!["presses"]!.GetValue<int>() == pressesBefore + 1, "real cursor click", "the button counted one press");

        // 3b. The virtual mouse driver, when installed: hand 1's own mouse clicks the button.
        var driver = MacDriverInput.TryOpen(2, out var driverWhy);
        if (driver is null) report(true, "virtual mouse driver", $"not installed ({driverWhy}); the hands use synthetic events");
        else
        {
            using (driver)
            using (var arbiter = new Arbiter(driver))
            {
                var c = arbiter.Acquire("selftest").Id;
                pressesBefore = state["button"]!["presses"]!.GetValue<int>();
                arbiter.RunAsync(c, new ClickGesture { X = button.Cx, Y = button.Cy }).Wait();
            }
            Thread.Sleep(400);
            state = State();
            report(state["button"]!["presses"]!.GetValue<int>() == pressesBefore + 1, "virtual mouse driver", $"{driverWhy}; its click pressed the button");
        }

        // 4. Local sight: text from Vision, the button found again by its picture.
        var reader = new MacScreenReader();
        var label = B(state, "label");
        sw.Restart();
        var hits = new MacOcr().ReadAsync(reader.Capture(new RectPx(label.X - 10, label.Y - 5, label.W + 20, label.H + 10)), default).Result;
        var text = string.Join(" ", hits.Select(h => h.Text));
        report(text.Contains("SELF TEST", StringComparison.OrdinalIgnoreCase), "text reading", $"read '{text}' in {sw.ElapsedMilliseconds} ms");
        var tpl = new Sight.Template("button", reader.Capture(button.Rect));
        sw.Restart();
        var around = new RectPx(button.X - 200, button.Y - 150, button.W + 400, button.H + 300);
        var found = Sight.TemplateMatcher.Find(tpl, reader.Capture(around));
        report(found.Any(f => Math.Abs(f.Bounds.X - button.X) <= 2 && Math.Abs(f.Bounds.Y - button.Y) <= 2), "image matching", $"{found.Count} match(es) in {sw.ElapsedMilliseconds} ms");

        // 5. The eyes: how long one desktop frame takes.
        var platform = new MacPlatform();
        var hub = new PerceptionHub();
        using (var grabber = new Host.FrameGrabber(hub, platform, 15))
        {
            Thread.Sleep(1500);
            report(hub.LastFrameAt > DateTime.UtcNow.AddSeconds(-1), "eyes", $"last frame grab took {grabber.LastGrabMs:0} ms at 15 frames/s");
        }
    }

    private static PointPx Cursor()
    {
        Sd.sd_cursor(out var x, out var y);
        return new PointPx((int)x, (int)y);
    }
}
