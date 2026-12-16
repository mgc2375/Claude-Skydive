using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using ClaudeSkydive.Access;

namespace ClaudeSkydive.Uia
{
    /// <summary>
    /// The accessibility layer on Windows: UI Automation. Reads controls in one round trip per
    /// level (cache requests), remembers the controls it has handed out so later calls can name
    /// them by id, and gives up on an app that does not answer instead of hanging the hand.
    /// </summary>
    public sealed class WindowsAccessibility : IAccessibility
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
        private readonly Dictionary<string, AutomationElement> _known = new Dictionary<string, AutomationElement>();
        private readonly Queue<string> _order = new Queue<string>();
        private readonly object _gate = new object();
        private readonly CacheRequest _cache;

        public WindowsAccessibility()
        {
            _cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            foreach (var p in new[]
            {
                AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
                AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty, AutomationElement.HasKeyboardFocusProperty,
                AutomationElement.IsPasswordProperty, AutomationElement.IsOffscreenProperty, AutomationElement.RuntimeIdProperty,
                AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty,
                AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
                AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsRangeValuePatternAvailableProperty,
                AutomationElement.IsScrollItemPatternAvailableProperty,
                ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty,
                TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty, ExpandCollapsePattern.ExpandCollapseStateProperty,
                RangeValuePattern.ValueProperty, RangeValuePattern.MinimumProperty, RangeValuePattern.MaximumProperty, RangeValuePattern.IsReadOnlyProperty,
            })
                _cache.Add(p);
        }

        // ------------------------------------------------------------------ reading

        public Task<UiElement?> ElementAtAsync(PointPx p, UiAction? able, CancellationToken ct) => Run(() =>
        {
            AutomationElement? e;
            using (_cache.Activate()) e = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            if (e is null) return null;
            if (able is null) return Describe(e);
            // The innermost control is often a label inside the button: walk out to the one that can.
            var walker = TreeWalker.ControlViewWalker;
            var node = e;
            for (var i = 0; i < 6 && node is not null; i++)
            {
                var d = Describe(node);
                if (able == UiAction.Click ? CanClick(d) : d.Actions.Contains(able.Value)) return d;
                if (d.Role == "window") break;
                using (_cache.Activate()) node = walker.GetParent(node);
            }
            return null;
        }, ct);

        public Task<IReadOnlyList<UiElement>> FindAllAsync(UiQuery q, RectPx? region, int max, CancellationToken ct) => Run<IReadOnlyList<UiElement>>(() =>
        {
            if (q.Id is not null)
            {
                var known = Known(q.Id);
                return known is null ? Array.Empty<UiElement>() : new[] { Describe(known) };
            }
            var hits = new List<UiElement>();
            foreach (var (scope, title, foreground) in Scopes(q.Window, region))
            {
                AutomationElementCollection all;
                using (_cache.Activate()) all = scope.FindAll(TreeScope.Descendants, Narrow(q));
                foreach (AutomationElement e in all)
                {
                    var d = Describe(e) with { Window = Trim(title) };
                    if (!q.Matches(d)) continue;
                    if (region is { } r && !(d.Bounds is { } b && Overlaps(r, b))) continue;
                    hits.Add(d);
                }
                if (hits.Count >= 500) break;
                // "The OK button" means the one in the window being worked in: when the foreground
                // window has it, the rest of the desktop is not searched at all (much faster).
                if (foreground && q.Window is null && region is null && hits.Count > 0) break;
            }
            return hits.OrderBy(h => (h.Bounds?.Y ?? 0) / 8).ThenBy(h => h.Bounds?.X ?? 0).Take(max).ToList();
        }, ct);

        public Task<UiTree> TreeAsync(UiQuery? root, RectPx? region, int depth, int max, CancellationToken ct) => Run(() =>
        {
            AutomationElement? top = null;
            if (root is not null && !root.IsEmpty)
            {
                top = root.Id is not null ? Known(root.Id) : null;
                if (top is null)
                {
                    var first = FindAllAsync(root, region, 1, ct).GetAwaiter().GetResult().FirstOrDefault();
                    if (first is not null) top = Known(first.Id);
                }
                if (top is null) throw new GestureException(ErrorCodes.Failed, $"no {root.Describe} on screen.");
            }
            else if (root?.Window is { } title)
                top = Scopes(title, region).Select(w => w.Element).FirstOrDefault() ?? throw new GestureException(ErrorCodes.Failed, $"no window '{title}' on screen.");
            else
            {
                var fg = NativeMethods.GetForegroundWindow();
                using (_cache.Activate()) top = fg == IntPtr.Zero ? null : AutomationElement.FromHandle(fg);
                top ??= AutomationElement.RootElement;
            }

            var nodes = new List<UiNode>();
            var truncated = false;
            var walker = TreeWalker.ControlViewWalker;
            void Walk(AutomationElement e, int level)
            {
                if (nodes.Count >= max) { truncated = true; return; }
                ct.ThrowIfCancellationRequested();
                var d = Describe(e);
                var inside = region is not { } r || d.Bounds is { } b && Overlaps(r, b) || level == 0;
                if (inside) nodes.Add(new UiNode(level, d));
                if (level >= depth) { if (inside && HasChild(walker, e)) truncated = true; return; }
                AutomationElement? child;
                using (_cache.Activate()) child = walker.GetFirstChild(e);
                while (child is not null)
                {
                    Walk(child, inside ? level + 1 : level);
                    if (nodes.Count >= max) { truncated = true; return; }
                    using (_cache.Activate()) child = walker.GetNextSibling(child);
                }
            }
            Walk(top, 0);
            return new UiTree(nodes, truncated);
        }, ct);

        public Task<UiElement?> FocusedAsync(CancellationToken ct) => Run(() =>
        {
            AutomationElement? e;
            using (_cache.Activate()) e = AutomationElement.FocusedElement;
            return e is null ? null : Describe(e);
        }, ct);

        // ------------------------------------------------------------------ acting

        public Task<UiElement> DoAsync(UiElement target, UiAction action, string? value, CancellationToken ct) => Run(() =>
        {
            var e = Known(target.Id) ?? throw new NotAccessibleException($"{target.Describe} is no longer on screen.");
            T Pattern<T>(AutomationPattern p) where T : BasePattern =>
                e.TryGetCurrentPattern(p, out var o) ? (T)o : throw new NotAccessibleException($"{target.Describe} cannot {UiElement.Wire(action)}.");
            try
            {
                switch (action)
                {
                    case UiAction.Invoke: Pattern<InvokePattern>(InvokePattern.Pattern).Invoke(); break;
                    case UiAction.Toggle: Pattern<TogglePattern>(TogglePattern.Pattern).Toggle(); break;
                    case UiAction.Select: Pattern<SelectionItemPattern>(SelectionItemPattern.Pattern).Select(); break;
                    case UiAction.Expand: Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Expand(); break;
                    case UiAction.Collapse: Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Collapse(); break;
                    case UiAction.SetValue: Pattern<ValuePattern>(ValuePattern.Pattern).SetValue(value ?? ""); break;
                    case UiAction.SetRange:
                        Pattern<RangeValuePattern>(RangeValuePattern.Pattern).SetValue(double.Parse(value ?? "0", System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    case UiAction.ScrollIntoView: Pattern<ScrollItemPattern>(ScrollItemPattern.Pattern).ScrollIntoView(); break;
                    case UiAction.Focus: e.SetFocus(); break;
                    default: throw new NotAccessibleException($"{UiElement.Wire(action)} is not an action here.");
                }
            }
            catch (ElementNotEnabledException) { throw new NotAccessibleException($"{target.Describe} is disabled."); }
            catch (InvalidOperationException ex) { throw new NotAccessibleException($"{target.Describe} refused: {ex.Message}"); }
            catch (ElementNotAvailableException) { throw new NotAccessibleException($"{target.Describe} is no longer on screen."); }
            // Invoke returns as soon as the app has the request; a moment later the control shows the result.
            try
            {
                AutomationElement after;
                using (_cache.Activate()) after = e.GetUpdatedCache(_cache);
                return Describe(after);
            }
            catch (ElementNotAvailableException) { return target; } // a button that closed its own dialog
        }, ct);

        // ------------------------------------------------------------------ plumbing

        /// <summary>UI Automation calls run on a thread-pool (MTA) thread, and stop waiting for an app that hangs.</summary>
        private static async Task<T> Run<T>(Func<T> body, CancellationToken ct)
        {
            var work = Task.Run(body, ct);
            var done = await Task.WhenAny(work, Task.Delay(Patience, ct)).ConfigureAwait(false);
            if (done != work)
            {
                ct.ThrowIfCancellationRequested();
                _ = work.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe it whenever it ends
                throw new GestureException(ErrorCodes.Failed, $"the app did not answer its accessibility layer within {Patience.TotalSeconds:0} s; nothing was done.");
            }
            try { return await work.ConfigureAwait(false); }
            catch (ElementNotAvailableException) { throw new NotAccessibleException("the control went away while it was being read."); }
            catch (System.Runtime.InteropServices.COMException ex) { throw new NotAccessibleException($"the app's accessibility layer failed ({ex.Message})."); }
        }

        private static IEnumerable<(AutomationElement Element, string Title, bool Foreground)> Scopes(string? window, RectPx? region)
        {
            var root = AutomationElement.RootElement;
            var windows = root.FindAll(TreeScope.Children, Condition.TrueCondition).Cast<AutomationElement>().ToList();
            // The foreground window first.
            var fg = NativeMethods.GetForegroundWindow();
            var fgIndex = fg == IntPtr.Zero ? -1 : windows.FindIndex(w => { try { return w.Current.NativeWindowHandle == fg.ToInt32(); } catch { return false; } });
            if (fgIndex > 0) { var top = windows[fgIndex]; windows.RemoveAt(fgIndex); windows.Insert(0, top); }
            for (var k = 0; k < windows.Count; k++)
            {
                var w = windows[k];
                string name;
                System.Windows.Rect r;
                try { name = w.Current.Name ?? ""; r = w.Current.BoundingRectangle; }
                catch (ElementNotAvailableException) { continue; }
                if (window is not null && name.IndexOf(window, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (region is { } want && !r.IsEmpty && !Overlaps(want, ToRect(r))) continue;
                yield return (w, name, k == 0 && fgIndex >= 0);
            }
        }

        /// <summary>Let UI Automation filter by role and id in the app's process; names are matched here (contains, any case).</summary>
        private static Condition Narrow(UiQuery q)
        {
            var parts = new List<Condition> { Automation.ControlViewCondition };
            if (q.Role is not null && ControlTypeOf(UiQuery.Normalise(q.Role)) is { } type)
                parts.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, type));
            if (q.AutomationId is not null)
                parts.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, q.AutomationId));
            if (q.Name is not null && q.Exact)
                parts.Add(new PropertyCondition(AutomationElement.NameProperty, q.Name.Trim(), PropertyConditionFlags.IgnoreCase));
            return parts.Count == 1 ? parts[0] : new AndCondition(parts.ToArray());
        }

        private static ControlType? ControlTypeOf(string role)
        {
            foreach (var f in typeof(ControlType).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                if (f.GetValue(null) is ControlType t && Role(t) == role) return t;
            return null;
        }

        private static string Role(ControlType? t) => t is null ? "control" : UiQuery.Normalise(t.ProgrammaticName.Replace("ControlType.", ""));

        private static bool CanClick(UiElement d) =>
            d.Actions.Contains(UiAction.Invoke) || d.Actions.Contains(UiAction.Toggle) || d.Actions.Contains(UiAction.Select) ||
            d.Actions.Contains(UiAction.Expand) || d.Actions.Contains(UiAction.Collapse);

        private static bool HasChild(TreeWalker walker, AutomationElement e)
        {
            try { return walker.GetFirstChild(e) is not null; } catch { return false; }
        }

        private UiElement Describe(AutomationElement e)
        {
            object Get(AutomationProperty p)
            {
                try { return e.GetCachedPropertyValue(p, true); }
                catch (InvalidOperationException) { return e.GetCurrentPropertyValue(p, true); }
            }
            bool Has(AutomationProperty p) => Get(p) is bool b && b;
            T? As<T>(object o) where T : struct => o is T v ? v : null;

            var id = Remember(e, Get(AutomationElement.RuntimeIdProperty) as int[]);
            var bounds = Get(AutomationElement.BoundingRectangleProperty) is System.Windows.Rect r && !r.IsEmpty && !double.IsInfinity(r.Width)
                ? ToRect(r) : (RectPx?)null;
            var actions = new List<UiAction>();
            if (Has(AutomationElement.IsInvokePatternAvailableProperty)) actions.Add(UiAction.Invoke);
            if (Has(AutomationElement.IsTogglePatternAvailableProperty)) actions.Add(UiAction.Toggle);
            if (Has(AutomationElement.IsSelectionItemPatternAvailableProperty)) actions.Add(UiAction.Select);
            bool? expanded = null;
            if (Has(AutomationElement.IsExpandCollapsePatternAvailableProperty))
            {
                var st = As<ExpandCollapseState>(Get(ExpandCollapsePattern.ExpandCollapseStateProperty));
                if (st != ExpandCollapseState.LeafNode) { actions.Add(UiAction.Expand); actions.Add(UiAction.Collapse); expanded = st is ExpandCollapseState.Expanded or ExpandCollapseState.PartiallyExpanded; }
            }
            var password = Has(AutomationElement.IsPasswordProperty);
            string? value = null;
            var readOnly = false;
            if (Has(AutomationElement.IsValuePatternAvailableProperty))
            {
                readOnly = Has(ValuePattern.IsReadOnlyProperty);
                if (!readOnly) actions.Add(UiAction.SetValue);
                value = password ? "(hidden)" : Get(ValuePattern.ValueProperty) as string;
                if (value is { Length: > 500 }) value = value.Substring(0, 500) + "...";
            }
            double? min = null, max = null;
            if (Has(AutomationElement.IsRangeValuePatternAvailableProperty))
            {
                if (!Has(RangeValuePattern.IsReadOnlyProperty)) actions.Add(UiAction.SetRange);
                min = As<double>(Get(RangeValuePattern.MinimumProperty));
                max = As<double>(Get(RangeValuePattern.MaximumProperty));
                value ??= As<double>(Get(RangeValuePattern.ValueProperty))?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (Has(AutomationElement.IsScrollItemPatternAvailableProperty)) actions.Add(UiAction.ScrollIntoView);
            bool? toggled = Has(AutomationElement.IsTogglePatternAvailableProperty)
                ? As<ToggleState>(Get(TogglePattern.ToggleStateProperty)) switch { ToggleState.On => true, ToggleState.Off => false, _ => (bool?)null } : null;
            bool? selected = Has(AutomationElement.IsSelectionItemPatternAvailableProperty) ? Has(SelectionItemPattern.IsSelectedProperty) : null;

            return new UiElement
            {
                Id = id,
                Name = Trim(Get(AutomationElement.NameProperty) as string),
                Role = Role(Get(AutomationElement.ControlTypeProperty) as ControlType),
                AutomationId = Trim(Get(AutomationElement.AutomationIdProperty) as string),
                Bounds = bounds,
                Value = value,
                Actions = actions,
                Enabled = Has(AutomationElement.IsEnabledProperty),
                Focused = Has(AutomationElement.HasKeyboardFocusProperty),
                ReadOnly = readOnly,
                Toggled = toggled,
                Selected = selected,
                Expanded = expanded,
                Min = min,
                Max = max,
            };
        }

        private string Remember(AutomationElement e, int[]? runtimeId)
        {
            var id = runtimeId is { Length: > 0 } ? string.Join(".", runtimeId.Select(i => i.ToString("x"))) : "e" + e.GetHashCode().ToString("x");
            lock (_gate)
            {
                if (!_known.ContainsKey(id))
                {
                    _order.Enqueue(id);
                    while (_order.Count > 4096) _known.Remove(_order.Dequeue());
                }
                _known[id] = e;
            }
            return id;
        }

        private AutomationElement? Known(string id)
        {
            lock (_gate) return _known.TryGetValue(id, out var e) ? e : null;
        }

        private static RectPx ToRect(System.Windows.Rect r) =>
            new RectPx((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));

        private static bool Overlaps(RectPx a, RectPx b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

        private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Length > 120 ? s.Substring(0, 120) + "..." : s;

        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        }
    }
}
