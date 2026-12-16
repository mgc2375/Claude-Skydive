using ClaudeSkydive.Access;
using ClaudeSkydive.Perception;
using ClaudeSkydive.Sight;

namespace ClaudeSkydive.Board;

public enum RecoveryAction { None, Accepted, Dismissed, Waited, Retry }

public sealed record RecoveryResult(RecoveryAction Action, string Detail);

/// <summary>
/// What a hand does when the screen surprises it, without waking a brain: read the dialog that
/// appeared (its title from the UI events; its text and buttons from the accessibility layer, or
/// from local sight when the app does not describe them), let the decision
/// model pick accept / dismiss / wait / retry / ask, and do it. Only "ask", an unsure decision, or a
/// risky accept on a message about deleting or replacing goes back to the brain.
/// </summary>
public sealed class Recovery
{
    private static readonly string[] AcceptWords = { "OK", "Yes", "Continue", "Close" };
    private static readonly string[] DismissWords = { "Cancel", "No", "Close" };
    private static readonly string[] RiskWords = { "delete", "remove", "replace", "overwrite", "discard", "lose", "lost", "permanently", "don't save", "do not save" };

    private readonly Arbiter _arbiter;
    private readonly PerceptionHub _eyes;
    private readonly IDecider _decider;
    private readonly DecisionPolicy _policy;

    public Recovery(Arbiter arbiter, PerceptionHub eyes, IDecider decider, DecisionPolicy policy)
    {
        _arbiter = arbiter; _eyes = eyes; _decider = decider; _policy = policy;
    }

    public async Task<RecoveryResult> TryAsync(int hand, string judgment, string expected, long sinceSeq, InputRoute? route, CancellationToken ct)
    {
        var events = _eyes.EventsAfter(sinceSeq);
        var dialog = events.LastOrDefault(e => e.Kind == UiKinds.WindowOpened && e.Ui is not null)?.Ui;

        string text = "", situation;
        var buttons = new List<TextHit>();
        var controls = new List<UiElement>();
        if (dialog?.Bounds is { } dbox && _arbiter.Access is { } access)
        {
            // The app's own description: exact words, exact buttons, and buttons that can be pressed
            // without the pointer or focus.
            try
            {
                controls = (await access.Reader.FindAllAsync(new UiQuery { Role = "button" }, dbox, 20, ct).ConfigureAwait(false))
                    .Where(b => b.Name is not null && b.Enabled).ToList();
                var words = await access.Reader.FindAllAsync(new UiQuery { Role = "text" }, dbox, 20, ct).ConfigureAwait(false);
                text = string.Join(" / ", words.Select(w => w.Name).Where(n => n is not null)).Trim();
                if (text.Length > 400) text = text[..400] + "...";
            }
            catch (Exception ex) when (ex is GestureException or NotAccessibleException or TimeoutException) { controls.Clear(); }
        }
        if (text.Length == 0 && dialog?.Bounds is { } box && _eyes.Finder is { CanReadText: true } finder)
        {
            try
            {
                var lines = await finder.ReadAsync(box, ct).ConfigureAwait(false);
                text = string.Join(" / ", lines.Select(l => l.Text)).Trim();
                if (text.Length > 400) text = text[..400] + "...";
                buttons = lines.Where(l => AcceptWords.Concat(DismissWords).Any(w => l.Text.Trim().Equals(w, StringComparison.OrdinalIgnoreCase))).ToList();
            }
            catch (GestureException) { /* no text: decide on the title alone */ }
        }
        situation = dialog is null
            ? $"Expected {expected}, but it did not happen and no new window appeared."
            : $"Expected {expected}; instead a window '{dialog.Name ?? dialog.Window}' appeared" +
              (text.Length > 0 ? $" saying: {text}" : "") +
              (controls.Count > 0 ? $" (buttons: {string.Join(", ", controls.Select(b => Plain(b.Name)))})"
               : buttons.Count > 0 ? $" (buttons: {string.Join(", ", buttons.Select(b => b.Text.Trim()))})" : "");

        var options = new List<(string Name, string? Description)>();
        if (dialog is not null)
        {
            options.Add(("accept", "press OK / Yes / Continue: the message is information, or confirms what the job meant to do"));
            options.Add(("dismiss", "press Cancel / No / Escape: the message asks for something the job did not intend"));
        }
        options.Add(("wait", "it is still working (loading, saving, progress): wait a moment"));
        options.Add(("retry", "the last action did not take effect: do it again"));
        options.Add((Jobs.None, "ask: the situation needs a decision the job does not cover"));

        var d = (await _decider.DecideAsync(new[] { new DecisionRequest($"Judgment: {judgment}\nSituation: {situation}", options) }, ct).ConfigureAwait(false))[0];
        var risky = RiskWords.Any(w => (text + " " + dialog?.Name).Contains(w, StringComparison.OrdinalIgnoreCase));
        var needed = d.Choice == "accept" && risky ? _policy.ActDestructive : _policy.Act;
        if (d.Choice == Jobs.None || d.Confidence < needed)
            return new(RecoveryAction.None, $"{situation} The decision model " +
                (d.Choice == Jobs.None ? "says to ask you" : $"was not sure enough ({d.Choice} {d.Confidence:0.00}{(risky ? ", the message is about deleting or replacing" : "")})") + ".");

        switch (d.Choice)
        {
            case "accept":
                await Press(hand, controls, buttons, AcceptWords, "enter", route, ct).ConfigureAwait(false);
                return new(RecoveryAction.Accepted, $"accepted '{dialog?.Name}' ({d.Confidence:0.00})");
            case "dismiss":
                await Press(hand, controls, buttons, DismissWords, "esc", route, ct).ConfigureAwait(false);
                return new(RecoveryAction.Dismissed, $"dismissed '{dialog?.Name}' ({d.Confidence:0.00})");
            case "wait":
                await Task.Delay(1500, ct).ConfigureAwait(false);
                return new(RecoveryAction.Waited, $"waited 1.5 s ({d.Confidence:0.00})");
            default:
                return new(RecoveryAction.Retry, $"retrying the last action ({d.Confidence:0.00})");
        }
    }

    /// <summary>
    /// Press the dialog's own button through the accessibility layer when it describes one; else click
    /// the button read on screen; else the key that means the same.
    /// </summary>
    private async Task Press(int hand, List<UiElement> controls, List<TextHit> buttons, string[] words, string key, InputRoute? route, CancellationToken ct)
    {
        var control = words.Select(w => controls.FirstOrDefault(b => Plain(b.Name).Equals(w, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(b => b is not null);
        if (control is not null)
        {
            try
            {
                await _arbiter.RunAsync(hand, new UiGesture { Element = new UiQuery { Id = control.Id }, Action = UiAction.Click }, ct).ConfigureAwait(false);
                return;
            }
            catch (GestureException) { /* the dialog would not take it that way: use the pointer */ }
        }
        var button = words.Select(w => buttons.FirstOrDefault(b => b.Text.Trim().Equals(w, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(b => b is not null);
        Gesture g = button is not null
            ? new ClickGesture { X = button.Bounds.X + button.Bounds.Width / 2, Y = button.Bounds.Y + button.Bounds.Height / 2 }
            : new KeysGesture { Combo = key };
        // Keys go to whatever has focus: a new dialog normally does, so use the real keyboard for them.
        await _arbiter.RunAsync(hand, g, g is KeysGesture ? InputRoute.Real : route, ct).ConfigureAwait(false);
    }

    /// <summary>"&amp;OK", "OK " → "OK": button names can carry access-key markers.</summary>
    private static string Plain(string? name) => (name ?? "").Replace("&", "").Trim();
}
