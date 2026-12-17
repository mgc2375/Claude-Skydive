using ClaudeSkydive.Access;
using ClaudeSkydive.Board;
using ClaudeSkydive.Direct;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Tests;

/// <summary>A pretend app's accessibility layer: a handful of controls that do what their patterns say.</summary>
internal sealed class FakeAccess : IAccessibility
{
    public sealed class Ctl
    {
        public string Id = "";
        public string Name = "";
        public string Role = "button";
        public RectPx Bounds;
        public List<UiAction> Actions = new();
        public string? Value;
        public bool? On;
        public bool Enabled = true;
        public int Invoked;
        public string Window = "App";
        public UiElement Describe() => new()
        {
            Id = Id, Name = Name, Role = Role, Bounds = Bounds, Actions = Actions, Value = Value, Toggled = On, Enabled = Enabled, Window = Window,
        };
    }

    public List<Ctl> Controls { get; } = new();
    public int DelayMs;
    private int _running;
    public int MaxConcurrent;
    public List<string> Log { get; } = new();

    public Ctl Add(string id, string name, string role, RectPx at, params UiAction[] actions)
    {
        var c = new Ctl { Id = id, Name = name, Role = role, Bounds = at, Actions = actions.ToList() };
        lock (Controls) Controls.Add(c);
        return c;
    }

    public Task<UiElement?> ElementAtAsync(PointPx p, UiAction? able, CancellationToken ct)
    {
        lock (Controls)
            return Task.FromResult(Controls.Where(c => c.Bounds.Contains(p))
                .Where(c => able is null || able == UiAction.Click ? true : c.Actions.Contains(able.Value))
                .OrderBy(c => c.Bounds.Width * c.Bounds.Height).FirstOrDefault()?.Describe());
    }

    public Task<IReadOnlyList<UiElement>> FindAllAsync(UiQuery q, RectPx? region, int max, CancellationToken ct)
    {
        lock (Controls)
            return Task.FromResult<IReadOnlyList<UiElement>>(Controls.Select(c => c.Describe())
                .Where(q.Matches).Where(e => region is not { } r || r.Contains(e.Center!.Value))
                .OrderBy(e => e.Bounds!.Value.Y / 8).ThenBy(e => e.Bounds!.Value.X).Take(max).ToList());
    }

    public Task<UiTree> TreeAsync(UiQuery? root, RectPx? region, int depth, int max, CancellationToken ct)
    {
        lock (Controls)
            return Task.FromResult(new UiTree(Controls.Take(max).Select(c => new UiNode(1, c.Describe())).ToList(), Controls.Count > max));
    }

    public Task<UiElement?> FocusedAsync(CancellationToken ct) => Task.FromResult<UiElement?>(null);

    public async Task<UiElement> DoAsync(UiElement e, UiAction action, string? value, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref _running);
        lock (Log) MaxConcurrent = Math.Max(MaxConcurrent, now);
        try
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, ct);
            Ctl c;
            lock (Controls) c = Controls.First(x => x.Id == e.Id);
            if (!c.Actions.Contains(action)) throw new NotAccessibleException($"{e.Describe} cannot {action}");
            switch (action)
            {
                case UiAction.Invoke: c.Invoked++; break;
                case UiAction.Toggle: c.On = !(c.On ?? false); break;
                case UiAction.SetValue or UiAction.SetRange: c.Value = value; break;
            }
            lock (Log) Log.Add($"{action} {c.Name}{(value is null ? "" : $" = {value}")}");
            return c.Describe();
        }
        finally { Interlocked.Decrement(ref _running); }
    }
}

/// <summary>Every window refuses direct input (elevated, 32-bit...): what the arbiter falls back from.</summary>
internal sealed class RefusingWindows : IWindowSystem
{
    public WindowTarget? At(PointPx screen) => new(new IntPtr(1), 1, screen, true, true);
    public PointPx ToClient(IntPtr hwnd, PointPx screen) => screen;
    public bool Prepare(WindowTarget target, out string? why) { why = "the window runs as administrator"; return false; }
    public bool Post(IntPtr hwnd, uint message, nuint wParam, nint lParam) => false;
    public uint ContextMessage => 0xC123;
}

public class AccessTests
{
    private static readonly ArbiterOptions Fast = new() { ClickHoldMs = 0, SettleMs = 0, MultiClickGapMs = 0 };

    private sealed class Rig : IDisposable
    {
        public FakeBackend Backend { get; } = new();
        public FakeAccess App { get; } = new();
        public Arbiter Arbiter { get; }
        public int A { get; }
        public int B { get; }
        public Rig()
        {
            Arbiter = new Arbiter(Backend, Fast) { Access = new AccessInput(App) };
            A = Arbiter.Acquire("a").Id;
            B = Arbiter.Acquire("b").Id;
        }
        public void Dispose() => Arbiter.Dispose();
    }

    [Fact]
    public async Task A_ui_action_presses_the_control_through_the_app_without_touching_the_pointer()
    {
        using var rig = new Rig();
        var ok = rig.App.Add("1", "OK", "button", new RectPx(100, 100, 80, 24), UiAction.Invoke);
        var r = await rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "ok", Role = "Button" } });
        Assert.Equal(1, ok.Invoked);
        Assert.Contains("accessibility", r.Gesture);
        Assert.Empty(rig.Backend.Events);
        Assert.Equal(new PointPx(140, 112), r.Position); // the marker shows where it acted
    }

    [Fact]
    public async Task Click_means_whatever_the_control_does_tick_pick_or_press()
    {
        using var rig = new Rig();
        var box = rig.App.Add("1", "Join walls", "check_box", new RectPx(10, 10, 100, 20), UiAction.Toggle);
        box.On = false;
        await rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "join" } });
        Assert.True(box.On);
        Assert.Contains("Toggle Join walls", rig.App.Log);
    }

    [Fact]
    public async Task Hands_act_on_controls_at_the_same_time_even_while_another_hand_holds_the_real_mouse()
    {
        using var rig = new Rig();
        rig.App.DelayMs = 120;
        for (var i = 0; i < 4; i++) rig.App.Add($"{i}", $"Field {i}", "edit", new RectPx(100, 100 + i * 40, 300, 24), UiAction.SetValue);
        var c = rig.Arbiter.Acquire("c").Id;
        await rig.Arbiter.RunAsync(c, new PressGesture { X = 900, Y = 900 }); // c now owns the real pointer

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(
            rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "Field 0" }, Action = UiAction.SetValue, Value = "3000" }),
            rig.Arbiter.RunAsync(rig.B, new UiGesture { Element = new UiQuery { Name = "Field 1" }, Action = UiAction.SetValue, Value = "200" }),
            rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "Field 2" }, Action = UiAction.SetValue, Value = "Level 1" }),
            rig.Arbiter.RunAsync(rig.B, new UiGesture { Element = new UiQuery { Name = "Field 3" }, Action = UiAction.SetValue, Value = "Brick" }));
        Assert.True(rig.App.MaxConcurrent >= 2, $"at most {rig.App.MaxConcurrent} ran at once");
        Assert.True(sw.ElapsedMilliseconds < 4 * 120, $"{sw.ElapsedMilliseconds} ms: they took turns");
        Assert.Equal(new[] { "3000", "200", "Level 1", "Brick" }, rig.App.Controls.Select(x => x.Value));
        await rig.Arbiter.RunAsync(c, new ReleaseGesture());
    }

    [Fact]
    public async Task The_access_route_turns_a_click_into_a_press_and_typing_into_setting_the_field()
    {
        using var rig = new Rig();
        var ok = rig.App.Add("1", "Apply", "button", new RectPx(100, 100, 80, 24), UiAction.Invoke);
        var field = rig.App.Add("2", "Height", "edit", new RectPx(100, 200, 200, 24), UiAction.SetValue);
        field.Value = "12";
        rig.Arbiter.SetRoute(rig.A, InputRoute.Access);
        await rig.Arbiter.RunAsync(rig.A, new ClickGesture { X = 120, Y = 110 });
        await rig.Arbiter.RunAsync(rig.A, new TypeGesture { Text = "00", FocusX = 150, FocusY = 210 });
        Assert.Equal(1, ok.Invoked);
        Assert.Equal("1200", field.Value); // typing adds to the end, as keys would
        Assert.Empty(rig.Backend.Events);
        // A drag has no accessibility meaning: said plainly, nothing done.
        var ex = await Assert.ThrowsAsync<GestureException>(() => rig.Arbiter.RunAsync(rig.A, new DragGesture { Path = { new[] { 1, 1 }, new[] { 50, 50 } } }));
        Assert.Contains("no accessibility equivalent", ex.Message);
    }

    [Fact]
    public async Task When_a_window_refuses_direct_input_auto_uses_the_accessibility_layer_before_the_shared_cursor()
    {
        using var rig = new Rig();
        rig.Arbiter.Direct = new DirectInput(new RefusingWindows());
        rig.Arbiter.SetRoute(rig.A, InputRoute.Auto);
        var ok = rig.App.Add("1", "OK", "button", new RectPx(100, 100, 80, 24), UiAction.Invoke);
        var r = await rig.Arbiter.RunAsync(rig.A, new ClickGesture { X = 130, Y = 110 });
        Assert.Equal(1, ok.Invoked);
        Assert.Contains("accessibility", r.Gesture);
        Assert.Empty(rig.Backend.Events);

        // Somewhere the app does not describe (a drawing canvas): the real pointer, as before.
        await rig.Arbiter.RunAsync(rig.A, new ClickGesture { X = 800, Y = 600 });
        Assert.Contains("1:move 800,600", rig.Backend.Events);
    }

    [Fact]
    public async Task A_control_can_be_a_target_for_ordinary_clicks_with_exact_bounds_and_no_reading()
    {
        using var rig = new Rig();
        rig.App.Add("1", "Wall", "list_item", new RectPx(400, 300, 200, 20), UiAction.Select);
        var finder = new Finder(new FakeScreen(1920, 1080), null, null, () => new RectPx(0, 0, 1920, 1080)) { Access = rig.App };
        rig.Arbiter.Finder = finder;
        await rig.Arbiter.RunAsync(rig.A, new ClickGesture { Target = new Target { Element = new UiQuery { Name = "Wall", Role = "list item" } } }, InputRoute.Real);
        Assert.Contains("1:move 500,310", rig.Backend.Events);
    }

    [Fact]
    public async Task Pausing_stops_ui_actions_too()
    {
        using var rig = new Rig();
        var ok = rig.App.Add("1", "OK", "button", new RectPx(100, 100, 80, 24), UiAction.Invoke);
        rig.Arbiter.Pause("test");
        var run = rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "OK" } });
        await Task.Delay(150);
        Assert.Equal(0, ok.Invoked);
        rig.Arbiter.Resume();
        await run;
        Assert.Equal(1, ok.Invoked);
    }

    [Fact]
    public async Task A_control_that_cannot_do_it_says_what_it_can_and_nothing_is_done()
    {
        using var rig = new Rig();
        rig.App.Add("1", "Title", "text", new RectPx(100, 100, 80, 24));
        var ex = await Assert.ThrowsAsync<GestureException>(() =>
            rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "Title" }, Action = UiAction.SetValue, Value = "x" }));
        Assert.Contains("cannot set_value", ex.Message);
        Assert.Contains("Nothing was done", ex.Message);
        var missing = await Assert.ThrowsAsync<GestureException>(() => rig.Arbiter.RunAsync(rig.A, new UiGesture { Element = new UiQuery { Name = "Nope" } }));
        Assert.Contains("nothing was done", missing.Message);
    }

    [Fact]
    public async Task A_sequence_mixes_ui_steps_with_pointer_steps()
    {
        using var rig = new Rig();
        var box = rig.App.Add("1", "Snap", "check_box", new RectPx(10, 10, 100, 20), UiAction.Toggle);
        await rig.Arbiter.RunAsync(rig.A, new SequenceGesture
        {
            Steps = { new UiGesture { Element = new UiQuery { Name = "Snap" } }, new ClickGesture { X = 700, Y = 500 } },
        }, InputRoute.Real);
        Assert.True(box.On);
        Assert.Contains("1:move 700,500", rig.Backend.Events);
    }

    [Fact]
    public void Ui_gestures_and_element_targets_travel_as_json()
    {
        var g = Json.Deserialize<Gesture>("""{"kind":"ui","element":{"name":"Width","role":"edit","window":"Properties"},"action":"set_value","value":"900"}""");
        var ui = Assert.IsType<UiGesture>(g);
        Assert.Equal(UiAction.SetValue, ui.Action);
        Assert.Equal("Properties", ui.Element!.Window);
        var c = Json.Deserialize<Gesture>("""{"kind":"click","target":{"element":{"id":"2a.1f"}}}""");
        Assert.Equal("2a.1f", Assert.IsType<ClickGesture>(c).Target!.Element!.Id);
        Assert.Contains("\"action\":\"set_range\"", Json.Serialize<Gesture>(new UiGesture { X = 1, Y = 2, Action = UiAction.SetRange, Value = "3" }));
    }

    [Fact]
    public void Roles_are_matched_however_they_are_written()
    {
        Assert.Equal("check_box", UiQuery.Normalise("CheckBox"));
        Assert.Equal("check_box", UiQuery.Normalise("check box"));
        Assert.Equal("list_item", UiQuery.Normalise("ListItem"));
        Assert.Equal("edit", UiQuery.Normalise("textbox"));
        var e = new UiElement { Id = "1", Name = "Base Constraint", Role = "combo_box", Window = "Properties" };
        Assert.True(new UiQuery { Name = "constraint", Role = "ComboBox", Window = "prop" }.Matches(e));
        Assert.False(new UiQuery { Name = "constraint", Exact = true }.Matches(e));
        Assert.Contains("[1] combo_box \"Base Constraint\"", e.Line());
    }

    [Fact]
    public async Task Recovery_presses_the_dialogs_own_button_through_the_app_when_it_describes_one()
    {
        using var rig = new Rig();
        var eyes = new PerceptionHub();
        eyes.AddFrame(Frames.Make(1, DateTime.UtcNow));
        var box = new RectPx(900, 500, 600, 300);
        rig.App.Add("t", "Elements were joined but are not touching.", "text", new RectPx(920, 550, 500, 20));
        var ok = rig.App.Add("ok", "&OK", "button", new RectPx(1300, 700, 60, 24), UiAction.Invoke);
        var seen = new List<string>();
        var recovery = new Recovery(rig.Arbiter, eyes, new ScriptedDecider(r => { seen.Add(r.State); return r.Options.Any(o => o.Name == "accept") ? ("accept", 0.92) : ("none", 0.9); }), new DecisionPolicy());
        var since = eyes.LatestSeq;
        eyes.Add(UiKinds.WindowOpened, "window opened: Warning", new[] { box }, new UiInfo("Warning", "Window", null, "Warning", box, null));
        var r = await recovery.TryAsync(rig.A, "save the model", "the save to finish", since, null, CancellationToken.None);
        Assert.Equal(RecoveryAction.Accepted, r.Action);
        Assert.Equal(1, ok.Invoked);
        Assert.Empty(rig.Backend.Events); // no pointer, no focus needed
        Assert.Contains(seen, s => s.Contains("Elements were joined") && s.Contains("buttons: OK"));
    }

    [Fact]
    public async Task A_playbook_waits_for_a_control_state_the_screen_cannot_show_reliably()
    {
        using var rig = new Rig();
        var eyes = new PerceptionHub { Access = rig.App };
        var ok = rig.App.Add("ok", "OK", "button", new RectPx(100, 100, 80, 24), UiAction.Invoke);
        ok.Enabled = false;
        var field = rig.App.Add("w", "Width", "edit", new RectPx(100, 200, 200, 24), UiAction.SetValue);
        _ = Task.Delay(200).ContinueWith(_ => { ok.Enabled = true; field.Value = "900"; });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await eyes.WaitAsync(new WatchCondition[]
        {
            new ControlCondition { Element = new UiQuery { Name = "OK", Role = "button" }, Enabled = true },
        }, TimeSpan.FromSeconds(3));
        Assert.True(r.Met);
        Assert.InRange(sw.ElapsedMilliseconds, 150, 1500);
        Assert.Contains("enabled", r.Description);

        var value = await eyes.WaitAsync(new WatchCondition[] { new ControlCondition { Element = new UiQuery { Name = "Width" }, ValueEquals = "900" } }, TimeSpan.FromSeconds(1));
        Assert.True(value.Met);

        lock (rig.App.Controls) rig.App.Controls.Remove(ok);
        var gone = await eyes.WaitAsync(new WatchCondition[] { new ControlCondition { Element = new UiQuery { Name = "OK" }, Present = false } }, TimeSpan.FromSeconds(1));
        Assert.True(gone.Met);
        var never = await eyes.WaitAsync(new WatchCondition[] { new ControlCondition { Element = new UiQuery { Name = "Width" }, ValueEquals = "1" } }, TimeSpan.FromMilliseconds(250));
        Assert.False(never.Met);
    }

    [Fact]
    public void Control_conditions_travel_as_json()
    {
        var c = Json.Deserialize<WatchCondition>("""{"type":"control","element":{"name":"Apply"},"enabled":true}""");
        Assert.True(Assert.IsType<ControlCondition>(c).Enabled);
        Assert.Equal("control 'Apply' enabled", c.Describe);
    }

    [Fact]
    public void Said_conditions_travel_as_json()
    {
        var c = Json.Deserialize<WatchCondition>("""{"type":"said","text_contains":"doors"}""");
        Assert.Equal("doors", Assert.IsType<SaidCondition>(c).TextContains);
        Assert.Equal("the person said something to Claude containing 'doors'", c.Describe);
    }

    [Fact]
    public async Task A_whole_form_is_filled_at_once()
    {
        using var rig = new Rig();
        rig.App.DelayMs = 100;
        for (var i = 0; i < 12; i++) rig.App.Add($"{i}", $"Param {i}", "edit", new RectPx(100, 100 + i * 30, 200, 24), UiAction.SetValue);
        var form = new SequenceGesture { Parallel = true };
        for (var i = 0; i < 12; i++) form.Steps.Add(new UiGesture { Element = new UiQuery { Name = $"Param {i}", Exact = true }, Action = UiAction.SetValue, Value = $"v{i}" });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await rig.Arbiter.RunAsync(rig.A, form);
        Assert.True(sw.ElapsedMilliseconds < 600, $"{sw.ElapsedMilliseconds} ms for 12 x 100 ms: they took turns");
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"v{i}"), rig.App.Controls.Select(x => x.Value));
        Assert.Contains("12 control action(s) at once", r.Gesture);
    }

    [Fact]
    public async Task One_wrong_name_in_a_form_fails_that_field_only_and_says_so()
    {
        using var rig = new Rig();
        rig.App.Add("a", "Height", "edit", new RectPx(100, 100, 200, 24), UiAction.SetValue);
        rig.App.Add("b", "Width", "edit", new RectPx(100, 140, 200, 24), UiAction.SetValue);
        var ex = await Assert.ThrowsAsync<GestureException>(() => rig.Arbiter.RunAsync(rig.A, new SequenceGesture
        {
            Parallel = true,
            Steps =
            {
                new UiGesture { Element = new UiQuery { Name = "Height" }, Action = UiAction.SetValue, Value = "3000" },
                new UiGesture { Element = new UiQuery { Name = "Depth" }, Action = UiAction.SetValue, Value = "1" },
                new UiGesture { Element = new UiQuery { Name = "Width" }, Action = UiAction.SetValue, Value = "200" },
            },
        }));
        Assert.Contains("1 of 3 failed", ex.Message);
        Assert.Contains("step 2", ex.Message);
        Assert.Contains("The other 2 were done", ex.Message);
        Assert.Equal(new[] { "3000", "200" }, rig.App.Controls.Select(x => x.Value));

        var mixed = await Assert.ThrowsAsync<GestureException>(() => rig.Arbiter.RunAsync(rig.A, new SequenceGesture
        {
            Parallel = true, Steps = { new UiGesture { Element = new UiQuery { Name = "Height" } }, new ClickGesture { X = 5, Y = 5 } },
        }));
        Assert.Contains("only ui steps", mixed.Message);
    }
}
