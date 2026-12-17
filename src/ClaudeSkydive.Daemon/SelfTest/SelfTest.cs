using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ClaudeSkydive.Direct;

namespace ClaudeSkydive.Daemon.SelfTest;

/// <summary>
/// skydived --selftest: checks, on this PC, everything that cannot be tested anywhere else, and
/// says plainly what passed. Runs in about 20 seconds; leave the mouse alone while it does.
/// </summary>
internal static class SelfTest
{
    private sealed record Ctrl(int X, int Y, int W, int H)
    {
        public int Cx => X + W / 2;
        public int Cy => Y + H / 2;
    }

    public static int Run()
    {
        AttachConsole(-1);
        var lines = new List<string>();
        var failures = 0;
        void Report(bool ok, string what, string detail)
        {
            if (!ok) failures++;
            var line = $"{(ok ? "PASS" : "FAIL")}  {what}: {detail}";
            lines.Add(line);
            Console.WriteLine(line);
        }

        var report = Path.Combine(Path.GetTempPath(), $"mc-selftest-{Environment.ProcessId}.json");
        Process? app = null;
        try
        {
            app = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--selftest-app \"{report}\"") { UseShellExecute = false });
            JsonElement state = default;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10_000 && !TryRead(report, out state)) Thread.Sleep(100);
            if (state.ValueKind != JsonValueKind.Object) { Report(false, "test window", "did not start"); return Finish(lines, failures); }
            Thread.Sleep(500);
            Ctrl C(string n) { var r = state.GetProperty(n).GetProperty("rect"); return new Ctrl(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("w").GetInt32(), r.GetProperty("h").GetInt32()); }
            Report(true, "test window", $"process {state.GetProperty("pid").GetInt32()}");

            // 1. The hook DLL loads and the context protocol is in place.
            using var ws = Direct.WindowsDirect.TryCreate(out var why);
            Report(ws is not null, "mchook.dll", why);
            if (ws is null) return Finish(lines, failures);
            var direct = new DirectInput(ws) { DragStepPx = 12, DragStepMs = 4 };

            // 2. Two hands drag two sliders in the same window at the same time.
            var a = C("a");
            var b = C("b");
            int X(Ctrl c, int value) => c.X + 12 + (c.W - 24) * value / 100; // the channel sits ~12 px inside the control
            var dragA = new DragGesture { Path = { new[] { X(a, 10), a.Cy }, new[] { X(a, 80), a.Cy } } };
            var dragB = new DragGesture { Path = { new[] { X(b, 90), b.Cy }, new[] { X(b, 20), b.Cy } } };
            sw.Restart();
            Task.WaitAll(direct.RunAsync(1, dragA, false, default), direct.RunAsync(2, dragB, false, default));
            var dragMs = sw.ElapsedMilliseconds;
            Thread.Sleep(600);
            TryRead(report, out state);
            int va = state.GetProperty("a").GetProperty("value").GetInt32(), vb = state.GetProperty("b").GetProperty("value").GetInt32();
            Report(Math.Abs(va - 80) <= 5 && Math.Abs(vb - 20) <= 5, "two simultaneous drags, same window",
                $"slider A {va} (wanted 80), slider B {vb} (wanted 20), {dragMs} ms");

            // 3. Two hands type into two fields of the same window at the same time.
            var t1 = C("t1");
            var t2 = C("t2");
            sw.Restart();
            Task.WaitAll(
                direct.RunAsync(1, new TypeGesture { Text = "alpha 123 FD30S", FocusX = t1.Cx, FocusY = t1.Cy }, false, default),
                direct.RunAsync(2, new TypeGesture { Text = "bravo 456 926", FocusX = t2.Cx, FocusY = t2.Cy }, false, default));
            var typeMs = sw.ElapsedMilliseconds;
            Thread.Sleep(600);
            TryRead(report, out state);
            string s1 = state.GetProperty("t1").GetProperty("text").GetString() ?? "", s2 = state.GetProperty("t2").GetProperty("text").GetString() ?? "";
            Report(s1 == "alpha 123 FD30S" && s2 == "bravo 456 926", "two simultaneous typists, same window", $"'{s1}' and '{s2}', {typeMs} ms");

            // 4. The real cursor was never needed for any of that.
            var button = C("button");
            var before = state.GetProperty("button").GetProperty("presses").GetInt32();
            var real = new Backends.SendInputBackend(1);
            using (var arbiter = new Arbiter(real))
            {
                var c = arbiter.Acquire("selftest").Id;
                arbiter.RunAsync(c, new ClickGesture { X = button.Cx, Y = button.Cy }).Wait();
            }
            Thread.Sleep(400);
            TryRead(report, out state);
            Report(state.GetProperty("button").GetProperty("presses").GetInt32() == before + 1, "real cursor click", "the button counted one press");

            // 4b. The accessibility layer: press the button and set a field through the app itself, two hands at once.
            try
            {
                var access = new ClaudeSkydive.Access.AccessInput(new ClaudeSkydive.Uia.WindowsAccessibility());
                var pressesBefore = state.GetProperty("button").GetProperty("presses").GetInt32();
                sw.Restart();
                Task.WaitAll(
                    access.RunAsync(new UiGesture { Element = new ClaudeSkydive.Access.UiQuery { Name = "Press me", Role = "button", Window = "self test" } }, default),
                    access.RunAsync(new UiGesture { X = t1.Cx, Y = t1.Cy, Action = ClaudeSkydive.Access.UiAction.SetValue, Value = "set by accessibility" }, default));
                var accessMs = sw.ElapsedMilliseconds;
                Thread.Sleep(400);
                TryRead(report, out state);
                var pressed = state.GetProperty("button").GetProperty("presses").GetInt32() == pressesBefore + 1;
                var set = state.GetProperty("t1").GetProperty("text").GetString() == "set by accessibility";
                Report(pressed && set, "accessibility layer", $"button pressed: {pressed}, field set: {set}, {accessMs} ms, pointer not used");
            }
            catch (Exception ex) { Report(false, "accessibility layer", ex.GetBaseException().Message); }

            // 5. Local sight: OCR reads the label; template matching finds the button again.
            var ocr = Sight.WindowsOcr.TryCreate(out var ocrWhy);
            var reader = new Sight.GdiScreenReader();
            if (ocr is null) Report(false, "text reading", ocrWhy);
            else
            {
                var l = C("label");
                sw.Restart();
                var hits = ocr.ReadAsync(reader.Capture(new RectPx(l.X - 10, l.Y - 5, l.W + 20, l.H + 10)), default).Result;
                var text = string.Join(" ", hits.Select(h => h.Text));
                Report(text.Contains("SELF TEST", StringComparison.OrdinalIgnoreCase), "text reading", $"read '{text}' in {sw.ElapsedMilliseconds} ms ({ocrWhy})");
            }
            var tpl = new ClaudeSkydive.Sight.Template("button", reader.Capture(new RectPx(button.X, button.Y, button.W, button.H)));
            sw.Restart();
            var found = ClaudeSkydive.Sight.TemplateMatcher.Find(tpl, reader.Capture(new RectPx(0, 0, 1920, 1080).Clip(Native.User32.VirtualScreen())));
            Report(found.Any(f => Math.Abs(f.Bounds.X - button.X) <= 2 && Math.Abs(f.Bounds.Y - button.Y) <= 2), "image matching",
                $"{found.Count} match(es) in {sw.ElapsedMilliseconds} ms");

            // 6. The eyes: how long one desktop frame takes.
            var hub = new ClaudeSkydive.Perception.PerceptionHub();
            using (var platform = new WindowsPlatform())
            using (var grabber = new Host.FrameGrabber(hub, platform, 15))
            {
                Thread.Sleep(1200);
                Report(hub.LastFrameAt > DateTime.UtcNow.AddSeconds(-1), "eyes", $"last frame grab took {grabber.LastGrabMs:0} ms at 15 frames/s");
            }
        }
        catch (Exception ex)
        {
            Report(false, "self test", ex.ToString());
        }
        finally
        {
            try { app?.Kill(); } catch { }
            try { File.Delete(report); } catch { }
        }
        return Finish(lines, failures);
    }

    private static RectPx Clip(this RectPx r, RectPx bounds)
    {
        var x0 = Math.Max(r.X, bounds.X); var y0 = Math.Max(r.Y, bounds.Y);
        var x1 = Math.Min(r.Right, bounds.Right); var y1 = Math.Min(r.Bottom, bounds.Bottom);
        return new RectPx(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
    }

    private static bool TryRead(string path, out JsonElement state)
    {
        state = default;
        try { state = JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone(); return true; }
        catch { return false; }
    }

    private static int Finish(List<string> lines, int failures)
    {
        var summary = failures == 0 ? "All checks passed." : $"{failures} check(s) failed.";
        Console.WriteLine(summary);
        var file = Path.Combine(DaemonInfo.Directory, "selftest.txt");
        try
        {
            Directory.CreateDirectory(DaemonInfo.Directory);
            File.WriteAllText(file, string.Join(Environment.NewLine, lines.Append(summary)) + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
        MessageBox.Show(string.Join("\n", lines.Append("").Append(summary).Append($"(saved to {file})")), "claude-skydive self test");
        return failures == 0 ? 0 : 1;
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
}
