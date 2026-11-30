using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace navigationshurely.services
{
    /// <summary>
    /// Runtime-only diagnostics stream shared by the application and terminal.
    /// Collections are changed on the owning WPF Dispatcher and are deliberately
    /// bounded so a long test session cannot grow without limit.
    /// </summary>
    public sealed class DiagnosticsService
    {
        public const int MaximumLogEntries = 1800;
        public const int MaximumKeyboardEntries = 2400;

        private readonly Dispatcher _dispatcher;
        private volatile bool _isCollecting;
        private long _sequence;

        public ObservableCollection<DiagnosticEntry> Entries { get; } = new();
        public ObservableCollection<KeyboardHistoryEntry> KeyboardHistory { get; } = new();

        public bool IsCollecting => _isCollecting;
        public string RetentionDescription =>
            $"RUNTIME ONLY  |  LOG {MaximumLogEntries:N0}  |  KEYS {MaximumKeyboardEntries:N0}  |  OLDEST ROTATE; NEXT TEST RUN STARTS FRESH";

        public DiagnosticsService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public void StartSession()
        {
            RunOnDispatcher(() =>
            {
                if (_isCollecting)
                    return;

                // A fresh test invocation starts a clean in-memory session. The
                // previous one remained available after StopSession until now.
                Entries.Clear();
                KeyboardHistory.Clear();
                _isCollecting = true;
                RecordCore("DiagnosticsService", "SESSION", "Diagnostics collection enabled.",
                    RetentionDescription);
            });
        }

        public void StopSession()
        {
            RunOnDispatcher(() =>
            {
                if (!_isCollecting)
                    return;

                RecordCore("DiagnosticsService", "SESSION", "Diagnostics collection disabled.",
                    "The in-memory session remains available until the next test invocation; no diagnostic data is persisted.");
                _isCollecting = false;
            });
        }

        public void Record(string source, string category, string message, string? details = null)
        {
            if (!_isCollecting)
                return;

            var entry = new DiagnosticEntry(
                Interlocked.Increment(ref _sequence),
                DateTime.Now,
                source ?? "Unknown",
                category ?? "General",
                message ?? string.Empty,
                details ?? string.Empty);

            RunOnDispatcher(() => AddBounded(Entries, entry, MaximumLogEntries));
        }

        public void RecordKey(string source, KeyEventArgs e)
        {
            if (!_isCollecting || e == null)
                return;

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            ModifierKeys modifiers = Keyboard.Modifiers;
            string keyName = FormatKey(key, modifiers);
            string origin = ResolveInputSource(source, e.OriginalSource);
            var entry = new KeyboardHistoryEntry(Interlocked.Increment(ref _sequence), DateTime.Now, origin, keyName);

            RunOnDispatcher(() => AddBounded(KeyboardHistory, entry, MaximumKeyboardEntries));
        }

        /// <summary>
        /// Text composition is diagnostic activity, not another keypress. It is
        /// recorded in the event stream so IME/composed input is visible without
        /// duplicating ordinary characters already captured by PreviewKeyDown.
        /// </summary>
        public void RecordTextInput(string source, string text, object? originalSource)
        {
            if (!_isCollecting || string.IsNullOrEmpty(text))
                return;

            // Ordinary ASCII key text is already represented by the one
            // PreviewKeyDown record. Preserve only composed or non-ASCII text,
            // so KeyDown + TextInput never doubles a normal printable key.
            if (text.Length == 1 && text[0] <= 0x7F)
                return;

            string origin = ResolveInputSource(source, originalSource);
            string safeText = text.Replace("\r", "\\r").Replace("\n", "\\n");
            if (safeText.Length > 80)
                safeText = safeText[..80] + "…";

            Record(origin, "TEXT INPUT", $"Text composition: {safeText}");
        }

        public void RecordEvent(string source, string eventName, string? payload = null)
        {
            Record(source, "EVENT", $"Raised {eventName}", payload);
        }

        private void RecordCore(string source, string category, string message, string details)
        {
            var entry = new DiagnosticEntry(
                Interlocked.Increment(ref _sequence),
                DateTime.Now,
                source,
                category,
                message,
                details);
            AddBounded(Entries, entry, MaximumLogEntries);
        }

        private void RunOnDispatcher(Action action)
        {
            if (_dispatcher.CheckAccess())
                action();
            else
                _dispatcher.BeginInvoke(DispatcherPriority.DataBind, action);
        }

        private static void AddBounded<T>(ObservableCollection<T> collection, T item, int maximum)
        {
            collection.Add(item);
            while (collection.Count > maximum)
                collection.RemoveAt(0);
        }

        private static string ResolveInputSource(string fallback, object? originalSource)
        {
            DependencyObject? current = originalSource as DependencyObject;
            while (current != null)
            {
                string typeName = current.GetType().Name;
                string elementName = (current as FrameworkElement)?.Name ?? string.Empty;

                if (elementName.Equals("VimCommandInput", StringComparison.OrdinalIgnoreCase))
                    return "Vim Command";
                if (elementName.Equals("VimBuffer", StringComparison.OrdinalIgnoreCase))
                    return "Vim Buffer";
                if (elementName.Equals("AdminInputDisplay", StringComparison.OrdinalIgnoreCase))
                    return "Terminal";

                if (typeName.Contains("VimCommandInput", StringComparison.OrdinalIgnoreCase))
                    return "Vim Command";
                if (typeName.Contains("VimBuffer", StringComparison.OrdinalIgnoreCase))
                    return "Vim Buffer";
                if (typeName.Contains("AdminInputDisplay", StringComparison.OrdinalIgnoreCase))
                    return "Terminal";

                current = GetParent(current);
            }

            return fallback;
        }

        private static DependencyObject? GetParent(DependencyObject current)
        {
            if (current is FrameworkContentElement contentElement)
                return contentElement.Parent;
            if (current is Visual || current is Visual3D)
                return VisualTreeHelper.GetParent(current);
            return LogicalTreeHelper.GetParent(current);
        }

        private static string FormatKey(Key key, ModifierKeys modifiers)
        {
            if (key is Key.LeftCtrl or Key.RightCtrl)
                return "CTRL";
            if (key is Key.LeftShift or Key.RightShift)
                return "SHIFT";
            if (key is Key.LeftAlt or Key.RightAlt)
                return "ALT";
            if (key is Key.LWin or Key.RWin)
                return "WIN";

            string name = key switch
            {
                Key.None => "UNKNOWN",
                Key.Return => "ENTER",
                Key.Back => "BACKSPACE",
                Key.Escape => "ESCAPE",
                Key.Space => "SPACE",
                Key.Tab => "TAB",
                Key.Delete => "DELETE",
                Key.Insert => "INSERT",
                Key.Left => "LEFT",
                Key.Right => "RIGHT",
                Key.Up => "UP",
                Key.Down => "DOWN",
                Key.PageUp => "PAGEUP",
                Key.PageDown => "PAGEDOWN",
                Key.Home => "HOME",
                Key.End => "END",
                Key.OemPlus => "=",
                Key.OemMinus => "-",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemQuestion => "/",
                Key.Oem1 => ";",
                Key.OemQuotes => "'",
                _ when (int)key >= (int)Key.A && (int)key <= (int)Key.Z => key.ToString(),
                _ when (int)key >= (int)Key.D0 && (int)key <= (int)Key.D9 => key.ToString()[1..],
                _ => key.ToString().ToUpperInvariant()
            };

            string prefix = string.Empty;
            if ((modifiers & ModifierKeys.Control) != 0) prefix += "CTRL+";
            if ((modifiers & ModifierKeys.Alt) != 0) prefix += "ALT+";
            if ((modifiers & ModifierKeys.Shift) != 0) prefix += "SHIFT+";
            if ((modifiers & ModifierKeys.Windows) != 0) prefix += "WIN+";
            return prefix + name;
        }
    }

    public sealed class DiagnosticEntry
    {
        public long Sequence { get; }
        public DateTime Timestamp { get; }
        public string Source { get; }
        public string Category { get; }
        public string Message { get; }
        public string Details { get; }
        public string DisplayText =>
            $"{Timestamp:HH:mm:ss.fff}  {Source} / {Category}  {Message}" +
            (string.IsNullOrWhiteSpace(Details) ? string.Empty : $"\n    {Details}");

        public DiagnosticEntry(long sequence, DateTime timestamp, string source,
            string category, string message, string details)
        {
            Sequence = sequence;
            Timestamp = timestamp;
            Source = source;
            Category = category;
            Message = message;
            Details = details;
        }
    }

    public sealed class KeyboardHistoryEntry
    {
        public long Sequence { get; }
        public DateTime Timestamp { get; }
        public string Source { get; }
        public string Key { get; }
        public string DisplayText => $"{Timestamp:HH:mm:ss.fff}  {Source,-12}  {Key}";

        public KeyboardHistoryEntry(long sequence, DateTime timestamp, string source, string key)
        {
            Sequence = sequence;
            Timestamp = timestamp;
            Source = source;
            Key = key;
        }
    }
}
