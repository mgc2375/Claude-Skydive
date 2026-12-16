namespace ClaudeSkydive.Tests;

public class ArbiterTests
{
    private static readonly ArbiterOptions Fast = new()
    {
        ClickHoldMs = 0, MultiClickGapMs = 0, DragStepMs = 0, SettleMs = 0,
        QueueTimeout = TimeSpan.FromSeconds(5), GrabTimeout = TimeSpan.FromSeconds(5), HumanGrace = TimeSpan.FromMilliseconds(300),
    };

    private static (FakeBackend, Arbiter) Make(ArbiterOptions? o = null)
    {
        var b = new FakeBackend();
        return (b, new Arbiter(b, o ?? Fast));
    }

    private static ClickGesture Click(int x, int y) => new() { X = x, Y = y };

    [Fact]
    public void Cursors_get_their_own_ids_up_to_the_backend_limit()
    {
        var (_, a) = Make();
        using (a)
        {
            var ids = Enumerable.Range(0, 4).Select(i => a.Acquire($"agent {i}").Id).ToList();
            Assert.Equal(new[] { 1, 2, 3, 4 }, ids);
            var ex = Assert.Throws<GestureException>(() => a.Acquire("one too many"));
            Assert.Equal(ErrorCodes.Busy, ex.Code);
            a.Release(2);
            Assert.Equal(2, a.Acquire("again").Id);
        }
    }

    [Fact]
    public async Task A_click_moves_then_presses_and_releases_on_that_cursors_device()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            var r = await a.RunAsync(c.Id, Click(100, 200));
            Assert.Equal(new[] { "1:move 100,200", "1:down Left", "1:up Left" }, b.Events);
            Assert.Equal(new PointPx(100, 200), r.Position);
        }
    }

    [Fact]
    public async Task Gestures_from_different_cursors_never_interleave()
    {
        var (b, a) = Make();
        b.EventDelayMs = 1;
        using (a)
        {
            var c1 = a.Acquire("a");
            var c2 = a.Acquire("b");
            var tasks = new List<Task>();
            for (var i = 0; i < 20; i++)
            {
                tasks.Add(a.RunAsync(c1.Id, Click(10 + i, 10)));
                tasks.Add(a.RunAsync(c2.Id, new DragGesture { Path = { new[] { 500, 500 }, new[] { 600, 520 } } }));
            }
            await Task.WhenAll(tasks);

            // Every gesture's events are contiguous: the cursor id only changes at a gesture boundary.
            var events = b.Events.ToList();
            var runs = new List<(string Cursor, List<string> Events)>();
            foreach (var e in events)
            {
                var id = e.Split(':')[0];
                if (runs.Count == 0 || runs[^1].Cursor != id || (e.Contains(":move") && runs[^1].Events.Any(x => x.Contains(":up"))))
                    runs.Add((id, new List<string>()));
                runs[^1].Events.Add(e);
            }
            Assert.Equal(40, runs.Count);
            foreach (var run in runs)
            {
                Assert.StartsWith($"{run.Cursor}:move", run.Events[0]);
                Assert.Equal(1, run.Events.Count(e => e.Contains(":down")));
                Assert.EndsWith(":up Left", run.Events[^1]);
            }
        }
    }

    [Fact]
    public async Task A_held_button_blocks_other_cursors_until_released()
    {
        var (b, a) = Make();
        using (a)
        {
            var holder = a.Acquire("holder");
            var other = a.Acquire("other");
            await a.RunAsync(holder.Id, new PressGesture { X = 50, Y = 50 });

            var blocked = a.RunAsync(other.Id, Click(300, 300));
            await Task.Delay(200);
            Assert.False(blocked.IsCompleted);

            // The holder can still act while holding.
            await a.RunAsync(holder.Id, new ReleaseGesture { X = 80, Y = 90 });
            await blocked;

            var events = b.Events.ToList();
            Assert.True(events.IndexOf("1:up Left") < events.IndexOf("2:move 300,300"));
            Assert.Contains("1:move 80,90", events);
        }
    }

    [Fact]
    public async Task A_forgotten_held_button_is_released_after_the_grab_timeout()
    {
        var (b, a) = Make(new ArbiterOptions
        {
            ClickHoldMs = 0, SettleMs = 0, GrabTimeout = TimeSpan.FromMilliseconds(200), QueueTimeout = TimeSpan.FromSeconds(5),
        });
        using (a)
        {
            var holder = a.Acquire("holder");
            var other = a.Acquire("other");
            await a.RunAsync(holder.Id, new PressGesture { X = 50, Y = 50 });
            await a.RunAsync(other.Id, Click(300, 300));
            Assert.Contains("1:up Left", b.Events);
            Assert.Equal(Buttons.None, a.Get(holder.Id)!.Held);
        }
    }

    [Fact]
    public async Task Nothing_is_pressed_if_the_pointer_lands_in_the_wrong_place()
    {
        var (b, a) = Make();
        b.MissBy = 5;
        using (a)
        {
            var c = a.Acquire("a");
            var ex = await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, Click(100, 100)));
            Assert.Equal(ErrorCodes.Failed, ex.Code);
            Assert.DoesNotContain(b.Events, e => e.Contains("down"));
        }
    }

    [Fact]
    public async Task People_come_first_agents_wait_after_real_input()
    {
        var (_, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            a.NotifyHumanInput();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await a.RunAsync(c.Id, Click(10, 10));
            Assert.True(sw.ElapsedMilliseconds >= 200, $"ran after {sw.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public async Task A_paused_arbiter_times_out_queued_gestures_with_the_reason()
    {
        var (b, a) = Make(Fast with { QueueTimeout = TimeSpan.FromMilliseconds(200) });
        using (a)
        {
            var c = a.Acquire("a");
            a.Pause("hotkey");
            var ex = await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, Click(10, 10)));
            Assert.Equal(ErrorCodes.Paused, ex.Code);
            Assert.Contains("hotkey", ex.Message);
            Assert.Empty(b.Events);
        }
    }

    [Fact]
    public async Task Releasing_a_cursor_lets_go_of_its_buttons()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            await a.RunAsync(c.Id, new PressGesture { X = 5, Y = 5, Button = MouseButton.Right });
            a.Release(c.Id);
            Assert.Contains("1:up Right", b.Events);
            Assert.Empty(a.List());
        }
    }

    [Fact]
    public async Task Moving_a_marker_does_not_touch_the_real_pointer()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            var r = await a.RunAsync(c.Id, new MoveGesture { X = 700, Y = 400 });
            Assert.Empty(b.Events);
            Assert.Equal(new PointPx(700, 400), a.Get(c.Id)!.Position);
            Assert.Equal(new PointPx(700, 400), r.Position);
        }
    }

    [Fact]
    public async Task Modifiers_wrap_the_click_and_typing_focuses_first()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            await a.RunAsync(c.Id, new ClickGesture { X = 1, Y = 1, Modifiers = new() { "ctrl" } });
            await a.RunAsync(c.Id, new TypeGesture { Text = "FD30S", FocusX = 40, FocusY = 50 });
            Assert.Equal(new[]
            {
                "key down 11", "1:move 1,1", "1:down Left", "1:up Left", "key up 11",
                "1:move 40,50", "1:down Left", "1:up Left", "text FD30S",
            }, b.Events);
        }
    }

    [Fact]
    public async Task Bad_gestures_are_refused_before_queueing()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            Assert.Equal(ErrorCodes.BadRequest, (await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, Click(5000, 10)))).Code);
            Assert.Equal(ErrorCodes.BadRequest, (await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new KeysGesture { Combo = "ctrl+banana" }))).Code);
            Assert.Equal(ErrorCodes.BadRequest, (await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new DragGesture { Path = { new[] { 1, 1 } } }))).Code);
            Assert.Equal(ErrorCodes.NoCursor, (await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(99, Click(5, 5)))).Code);
            Assert.Empty(b.Events);
        }
    }

    [Fact]
    public async Task Emergency_stop_releases_buttons_and_drops_queued_gestures()
    {
        var (b, a) = Make();
        using (a)
        {
            var holder = a.Acquire("holder");
            var other = a.Acquire("other");
            await a.RunAsync(holder.Id, new PressGesture { X = 50, Y = 50 });
            var queued = a.RunAsync(other.Id, Click(300, 300));
            a.EmergencyStop("test");
            var ex = await Assert.ThrowsAsync<GestureException>(() => queued);
            Assert.Equal(ErrorCodes.Paused, ex.Code);
            await Task.Delay(200);
            Assert.Contains("1:up Left", b.Events);
            Assert.DoesNotContain("2:move 300,300", b.Events);
        }
    }

    [Fact]
    public async Task An_atomic_sequence_is_never_interleaved()
    {
        var (b, a) = Make();
        b.EventDelayMs = 1;
        using (a)
        {
            var c1 = a.Acquire("a");
            var c2 = a.Acquire("b");
            var seq = new SequenceGesture { Steps = { Click(1, 1), new TypeGesture { Text = "x" }, Click(2, 2), new WaitGesture { Ms = 5 }, Click(3, 3) } };
            var t1 = a.RunAsync(c1.Id, seq);
            var t2 = a.RunAsync(c2.Id, Click(500, 500));
            await Task.WhenAll(t1, t2);
            var events = b.Events.ToList();
            var first = events.IndexOf("1:move 1,1");
            var last = events.IndexOf("1:move 3,3");
            var other = events.IndexOf("2:move 500,500");
            Assert.True(other < first || other > last + 2, string.Join(" | ", events));
        }
    }

    [Fact]
    public async Task A_failing_step_says_which_steps_were_done()
    {
        var (b, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            // Typing needs no pointer; the click after it lands off target, so it presses nothing.
            b.MissBy = 4;
            var ex = await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new SequenceGesture { Steps = { new TypeGesture { Text = "ok" }, Click(9, 9) } }));
            Assert.Contains("Step 2", ex.Message);
            Assert.Contains("Steps 1-1 were done", ex.Message);
            Assert.Contains("text ok", b.Events);
        }
    }

    [Fact]
    public async Task Sequences_refuse_waits_alone_nesting_and_held_buttons()
    {
        var (_, a) = Make();
        using (a)
        {
            var c = a.Acquire("a");
            await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new WaitGesture { Ms = 10 }));
            await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new SequenceGesture { Steps = { new SequenceGesture { Steps = { Click(1, 1) } } } }));
            await Assert.ThrowsAsync<GestureException>(() => a.RunAsync(c.Id, new SequenceGesture { Steps = { new PressGesture { X = 1, Y = 1 } } }));
        }
    }

    [Fact]
    public async Task Default_timings_keep_a_click_and_a_long_drag_fast()
    {
        // Sum the pauses the arbiter itself asks for: deterministic, unlike timing a shared CI machine.
        var b = new FakeBackend();
        using var a = new Arbiter(b);
        var paused = 0;
        a.SleepHook = ms => Interlocked.Add(ref paused, ms);
        var c = a.Acquire("a");

        await a.RunAsync(c.Id, Click(10, 10));
        Assert.True(paused <= 30, $"a click pauses {paused} ms");

        paused = 0;
        await a.RunAsync(c.Id, new DragGesture { Path = { new[] { 0, 0 }, new[] { 1900, 1000 } } });
        Assert.True(paused <= 120, $"a full-screen drag pauses {paused} ms");
    }
}
