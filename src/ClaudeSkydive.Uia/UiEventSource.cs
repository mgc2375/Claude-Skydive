using System;
using System.Threading;
using System.Windows.Automation;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Uia
{
    /// <summary>
    /// Reports UI Automation events the moment Windows raises them: a window or menu opening,
    /// focus moving, and the focused field's value changing. Positions are physical screen pixels.
    /// Password fields never report their value.
    /// </summary>
    public sealed class UiEventSource : IDisposable
    {
        private readonly Action<string, UiInfo> _sink;
        private readonly object _gate = new object();
        private AutomationElement? _valueElement;
        private AutomationPropertyChangedEventHandler? _valueHandler;
        private bool _disposed;

        public UiEventSource(Action<string, UiInfo> sink)
        {
            _sink = sink;
            // UI Automation clients should register from an MTA thread, not the UI thread.
            var t = new Thread(Register) { IsBackground = true, Name = "claude-skydive uia" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join();
        }

        private void Register()
        {
            var root = AutomationElement.RootElement;
            Automation.AddAutomationEventHandler(WindowPattern.WindowOpenedEvent, root, TreeScope.Subtree, (s, _) => Emit(UiKinds.WindowOpened, s));
            Automation.AddAutomationEventHandler(AutomationElement.MenuOpenedEvent, root, TreeScope.Subtree, (s, _) => Emit(UiKinds.MenuOpened, s));
            Automation.AddAutomationEventHandler(AutomationElement.MenuClosedEvent, root, TreeScope.Subtree, (s, _) => Emit(UiKinds.MenuClosed, s));
            Automation.AddAutomationFocusChangedEventHandler(OnFocus);
        }

        private void OnFocus(object sender, AutomationFocusChangedEventArgs e)
        {
            if (sender is not AutomationElement element) return;
            Emit(UiKinds.Focus, element);
            WatchValue(element);
        }

        /// <summary>Follow value changes of whatever has focus (registering on the whole desktop would be far too heavy).</summary>
        private void WatchValue(AutomationElement element)
        {
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    if (_valueElement is not null && _valueHandler is not null)
                        Automation.RemoveAutomationPropertyChangedEventHandler(_valueElement, _valueHandler);
                }
                catch { /* the old element is gone */ }
                _valueElement = null;
                _valueHandler = null;
                try
                {
                    if (!(bool)element.GetCurrentPropertyValue(AutomationElement.IsValuePatternAvailableProperty)) return;
                    _valueHandler = (s, _) => Emit(UiKinds.Value, s);
                    Automation.AddAutomationPropertyChangedEventHandler(element, TreeScope.Element, _valueHandler, ValuePattern.ValueProperty);
                    _valueElement = element;
                }
                catch { /* elements can vanish at any moment */ }
            }
        }

        private void Emit(string kind, object? sender)
        {
            if (_disposed || sender is not AutomationElement element) return;
            try { _sink(kind, Describe(element)); }
            catch { /* the element vanished mid-read, or the sink failed: drop this one event */ }
        }

        public static UiInfo Describe(AutomationElement element)
        {
            var current = element.Current;
            var type = current.ControlType?.ProgrammaticName?.Replace("ControlType.", "");
            var r = current.BoundingRectangle;
            RectPx? bounds = r.IsEmpty || double.IsInfinity(r.Width) ? null
                : new RectPx((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
            string? value = null;
            try
            {
                if (current.IsPassword) value = "(hidden)";
                else if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                {
                    var v = ((ValuePattern)vp).Current.Value ?? "";
                    value = v.Length > 200 ? v.Substring(0, 200) + "..." : v;
                }
            }
            catch { }
            return new UiInfo(Trim(current.Name), type, Trim(current.AutomationId), WindowTitle(element), bounds, value);
        }

        private static string? WindowTitle(AutomationElement element)
        {
            try
            {
                var walker = TreeWalker.ControlViewWalker;
                var node = element;
                var root = AutomationElement.RootElement;
                for (var depth = 0; depth < 50; depth++)
                {
                    var parent = walker.GetParent(node);
                    if (parent is null || parent == root) return Trim(node.Current.Name);
                    node = parent;
                }
            }
            catch { }
            return null;
        }

        private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Length > 120 ? s.Substring(0, 120) + "..." : s;

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            try { Automation.RemoveAllEventHandlers(); } catch { }
        }
    }
}
