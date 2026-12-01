using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace WpfAutomationMcp;

public sealed partial class UiaSession
{
    private const uint OwnerWindow = 4;
    private const uint RootWindow = 2;
    private const int PopupStyle = unchecked((int)0x80000000);
    private const int CaptionStyle = 0x00C00000;
    private const int ToolWindowStyle = 0x80;

    private sealed record NativeWindow(IntPtr Handle, int Pid, IntPtr Owner, string ClassName, string Title, bool Enabled)
    {
        public object Describe() => new { handle = Handle.ToInt64(), pid = Pid, owner = Owner.ToInt64(),
            className = ClassName, title = Clip(Title, 160), enabled = Enabled };

        public bool IsKnownDecoration =>
            ClassName.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
            IsShadow(ClassName) || IsShadow(Title);
    }

    private sealed record WindowRoot(NativeWindow Native, AutomationElement Element, bool Modal);
    private sealed record PopupExpansion(IntPtr Anchor, AutomationElement Source, HashSet<IntPtr> Handles, long Recorded);
    private PopupExpansion? popupExpansion;

    private sealed class ScopeEvidence(long? requested)
    {
        public long? requestedWindowHandle { get; } = requested;
        public object? root { get; set; }
        public object? matchedRoot { get; set; }
        public object? blockingWindow { get; set; }
        public object? activation { get; set; }
        public string? pointerStatus { get; set; }
        public string? view { get; set; }
        public int? candidateCount { get; set; }
        public bool candidateCountTruncated { get; set; }
        public int? offscreenCount { get; set; }
        public int? outsideWindowCount { get; set; }
        public object? anchorElement { get; set; }
        public object? withinElement { get; set; }
        public int? withinCandidateCount { get; set; }
        public string? popupSearch { get; set; }
        public List<object> consideredPopups { get; } = [];
    }

    private ScopeEvidence? scope;
    internal object? Scope => scope;

    private static long? RequestedWindow(JsonElement args)
    {
        if (!args.TryGetProperty("windowHandle", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var handle) || handle <= 0 || IntPtr.Size == 4 && handle > uint.MaxValue)
            throw new WindowScopeException("invalid_window_handle", "windowHandle must be a positive native window handle.");
        return handle;
    }

    private static NativeWindow NativeInfo(IntPtr handle, int pid)
    {
        var caption = new StringBuilder(513);
        var className = new StringBuilder(256);
        GetWindowText(handle, caption, caption.Capacity);
        GetClassName(handle, className, className.Capacity);
        return new(handle, pid, GetWindow(handle, OwnerWindow), className.ToString(), caption.ToString(), IsWindowEnabled(handle));
    }

    private List<NativeWindow> VisibleWindows()
    {
        if (process == null || process.HasExited)
            throw new InvalidOperationException("No live attachment. Call launch_or_attach first.");
        int target = process.Id;
        var windows = new List<NativeWindow>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid == target && IsWindowVisible(handle)) windows.Add(NativeInfo(handle, pid));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static bool IsOwnedBy(NativeWindow window, IntPtr anchor)
    {
        var owner = window.Owner;
        for (int depth = 0; depth < 32 && owner != IntPtr.Zero; depth++, owner = GetWindow(owner, OwnerWindow))
        {
            if (owner == anchor) return true;
        }
        return false;
    }

    private static bool IsModal(AutomationElement element) =>
        element.Patterns.Window.TryGetPattern(out var pattern) && pattern.IsModal.ValueOrDefault && element.IsEnabled;

    private static bool IsShadow(string? value) =>
        string.Equals(value, "ActiproWindowChromeShadow", StringComparison.OrdinalIgnoreCase);

    private bool IsDecoration(NativeWindow native, AutomationElement element)
    {
        if (native.IsKnownDecoration) return true;
        var type = element.ControlType;
        if (type == ControlType.ToolTip || IsShadow(element.Properties.ClassName.ValueOrDefault)) return true;
        if (type == ControlType.Window && IsShadow(element.Properties.Name.ValueOrDefault)) return true;
        if (native.Title.Length != 0) return false;
        var walker = automation.TreeWalkerFactory.GetControlViewWalker();
        var child = walker.GetFirstChild(element);
        return child?.ControlType == ControlType.ToolTip && walker.GetNextSibling(child) == null;
    }

    private WindowRoot? ResolveWindow(long? requested, bool required = true, bool probeTreeRoot = false)
    {
        if (process == null || process.HasExited)
            throw new InvalidOperationException("No live attachment. Call launch_or_attach first.");
        CheckArchitecture(process);
        if (requested.HasValue)
        {
            var handle = (IntPtr)requested.Value;
            var native = ValidatePin(handle);
            var element = WindowFromHandle(handle, probeTreeRoot);
            if (IsDecoration(native, element))
                throw new WindowScopeException("window_is_decoration", "The requested window is a shadow or tooltip.");
            return new(native, element, IsModal(element));
        }

        var windows = VisibleWindows();
        var foreground = GetForegroundWindow();
        var ranked = windows.Where(w => w.Enabled && !w.IsKnownDecoration)
            .OrderByDescending(w => w.Handle == foreground);
        var ordinary = new List<WindowRoot>();
        Exception? unavailable = null;
        foreach (var native in ranked)
        {
            try
            {
                var candidate = ProbeWindow(native);
                if (candidate?.Modal == true) return candidate;
                if (candidate != null) ordinary.Add(candidate);
            }
            catch (Exception ex) when (ex is TreeRootTimeoutException || WindowElementUnavailable(ex))
            {
                // A stale splash, shadow, or popup must not mask an independently usable root.
                unavailable ??= ex;
            }
        }

        var chosen = ordinary.FirstOrDefault(w => w.Native.Handle == foreground &&
            (w.Native.Owner == IntPtr.Zero || w.Native.Title.Length != 0 || !ordinary.Any(other => IsOwnedBy(w.Native, other.Native.Handle))))
            ?? ordinary.FirstOrDefault(w => w.Native.Owner == IntPtr.Zero)
            ?? ordinary.FirstOrDefault(w => w.Native.Title.Length != 0)
            ?? ordinary.FirstOrDefault();
        if (chosen == null && unavailable != null) throw unavailable;
        if (chosen == null && required) throw new InvalidOperationException("No enabled visible window for the attached process.");
        return chosen;
    }

    private WindowRoot? ProbeWindow(NativeWindow native)
    {
        var connection = automation.ConnectionTimeout;
        var transaction = automation.TransactionTimeout;
        try
        {
            automation.ConnectionTimeout = automation.TransactionTimeout = TimeSpan.FromMilliseconds(250);
            var element = FromNativeHandle(native.Handle);
            return IsDecoration(native, element) ? null : new(native, element, IsModal(element));
        }
        catch (Exception ex) when (WindowProbeTimedOut(ex)) { throw new TreeRootTimeoutException(ex); }
        finally
        {
            automation.ConnectionTimeout = connection;
            automation.TransactionTimeout = transaction;
        }
    }

    private NativeWindow ValidatePin(IntPtr handle, bool recordRoot = true)
    {
        if (GetWindowThreadProcessId(handle, out var pid) == 0 || !IsWindow(handle))
            throw new WindowScopeException("invalid_window_handle", $"Window handle {handle.ToInt64()} is no longer valid.");
        var native = NativeInfo(handle, pid);
        if (recordRoot && scope != null) scope.root = native.Describe();
        if (pid != ProcessId)
            throw new WindowScopeException("window_pid_mismatch", $"Window PID {pid} does not match attached PID {ProcessId}.");
        if (GetAncestor(handle, RootWindow) != handle)
            throw new WindowScopeException("window_not_top_level", "The requested handle is not a top-level window.");
        if (!IsWindowVisible(handle))
            throw new WindowScopeException("window_not_visible", "The requested window is no longer visible.");
        if (!native.Enabled)
        {
            var blocker = VisibleWindows().FirstOrDefault(w => w.Enabled && !w.IsKnownDecoration && IsOwnedBy(w, handle) &&
                (w.ClassName == "#32770" || IsModal(WindowFromHandle(w.Handle, probeTreeRoot: false))));
            if (blocker != null)
            {
                if (scope != null) scope.blockingWindow = blocker.Describe();
                throw new WindowScopeException("window_blocked_by_modal", $"The requested window is disabled by owned modal {blocker.Handle.ToInt64()}.");
            }
            throw new WindowScopeException("window_disabled", "The requested window is disabled.");
        }
        return native;
    }

    private WindowRoot? OperationRoot(JsonElement args, bool required = true, bool probeTreeRoot = false)
    {
        var requested = RequestedWindow(args);
        scope = new(requested);
        var result = ResolveWindow(requested, required, probeTreeRoot);
        if (result != null) scope.root = result.Native.Describe();
        return result;
    }

    private IntPtr ElementTopLevelWindow(AutomationElement element)
    {
        var walker = automation.TreeWalkerFactory.GetRawViewWalker();
        var current = element;
        for (int depth = 0; current != null && depth < 48; depth++, current = walker.GetParent(current))
        {
            var handle = current.Properties.NativeWindowHandle.ValueOrDefault;
            if (handle != IntPtr.Zero) return GetAncestor(handle, RootWindow);
        }
        return IntPtr.Zero;
    }

    private void ValidateActionRoot(JsonElement args, WindowRoot root, WindowRoot matched)
    {
        if (!RequestedWindow(args).HasValue) return;
        ValidatePin(root.Native.Handle);
        if (matched.Native.Handle != root.Native.Handle)
        {
            var popup = ValidatePin(matched.Native.Handle, recordRoot: false);
            if (!IsOwnedBy(popup, root.Native.Handle))
                throw new WindowScopeException("popup_scope_changed", "The matched popup no longer belongs to the requested window.");
        }
    }

    private object ActivateWindow(JsonElement args)
    {
        if (!RequestedWindow(args).HasValue)
            throw new ArgumentException("activate_window requires an explicit windowHandle.");
        var window = OperationRoot(args)!;
        var actual = EnsureForeground(window);
        return new { window = window.Native.Describe(), foreground = actual.ToInt64(), scope = Scope };
    }

    private IntPtr EnsureForeground(WindowRoot window)
    {
        var handle = window.Native.Handle;
        var before = GetForegroundWindow();
        bool? restoreRequested = null;
        if (IsIconic(handle))
        {
            restoreRequested = ShowWindowAsync(handle, 9); // SW_RESTORE
            var restoreDeadline = Stopwatch.StartNew();
            while (IsIconic(handle) && restoreDeadline.ElapsedMilliseconds < 750)
                Thread.Sleep(25);
            if (IsIconic(handle))
                throw new WindowScopeException("window_restore_failed", "The requested window is still minimized.");
            ValidatePin(handle);
        }
        bool? requested = null;
        bool? raised = null;
        string? focusError = null;
        if (GetForegroundWindow() != handle)
        {
            requested = SetForegroundWindow(handle);
            if (!WaitForForeground(handle))
            {
                ValidatePin(handle);
                try { window.Element.FrameworkAutomationElement.SetFocus(); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException || WindowElementUnavailable(ex) || WindowProbeTimedOut(ex))
                {
                    focusError = ex.GetType().Name;
                }
            }
            if (GetForegroundWindow() != handle)
            {
                ValidatePin(handle);
                raised = BringWindowToTop(handle);
            }
            WaitForForeground(handle);
        }
        var actual = GetForegroundWindow();
        scope!.activation = new { restoreRequested, requested, focusError, raised, foregroundBefore = before.ToInt64(), foregroundAfter = actual.ToInt64() };
        if (actual != handle)
            throw new WindowScopeException("window_activation_denied", "Windows did not activate the requested window.");
        ValidatePin(handle);
        return actual;
    }

    private static bool WaitForForeground(IntPtr handle)
    {
        var deadline = Stopwatch.StartNew();
        while (GetForegroundWindow() != handle && deadline.ElapsedMilliseconds < 600)
            Thread.Sleep(25);
        return GetForegroundWindow() == handle;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hwnd);

    private static bool HasPopupStyle(IntPtr handle)
    {
        var style = GetWindowLong(handle, -16);
        return (style & PopupStyle) != 0 && (style & CaptionStyle) == 0;
    }

    private void CaptureOpenedPopups(PopupExpansion before)
    {
        var observed = new HashSet<IntPtr>();
        var timer = Stopwatch.StartNew();
        do
        {
            foreach (var window in VisibleWindows())
            {
                if (window.Enabled && !window.IsKnownDecoration && !before.Handles.Contains(window.Handle) &&
                    IsOwnedBy(window, before.Anchor) && HasPopupStyle(window.Handle))
                    observed.Add(window.Handle);
            }
            var remaining = 250 - timer.ElapsedMilliseconds;
            if (remaining > 0) Thread.Sleep((int)Math.Min(35, remaining));
        } while (timer.ElapsedMilliseconds < 250);
        popupExpansion = before with { Handles = observed, Recorded = Environment.TickCount64 };
    }

    private IEnumerable<WindowRoot> PopupRoots(JsonElement args, WindowRoot anchor)
    {
        if (!Flag(args, "includeOwnedPopups")) yield break;
        if (!RequestedWindow(args).HasValue)
            throw new ArgumentException("includeOwnedPopups requires an explicit windowHandle.");
        var context = popupExpansion;
        if (context == null || context.Anchor != anchor.Native.Handle || Environment.TickCount64 - context.Recorded > 60000)
        {
            scope!.popupSearch = "no_recent_expansion";
            yield break;
        }
        if (context.Source.Patterns.ExpandCollapse.TryGetPattern(out var expansion) &&
            expansion.ExpandCollapseState.ValueOrDefault == ExpandCollapseState.Collapsed)
        {
            scope!.popupSearch = "source_collapsed";
            yield break;
        }

        scope!.popupSearch = "same_pid_owned_after_expand";
        foreach (var candidate in VisibleWindows().Where(w => w.Handle != anchor.Native.Handle).Take(32))
        {
            string? rejected = candidate.IsKnownDecoration ? "decoration" :
                !candidate.Enabled ? "disabled" :
                !context.Handles.Contains(candidate.Handle) ? "not_observed_after_expand" :
                !IsOwnedBy(candidate, anchor.Native.Handle) ? "owner_mismatch" : null;
            if (rejected == null)
            {
                var extendedStyle = GetWindowLong(candidate.Handle, -20);
                if (!HasPopupStyle(candidate.Handle))
                    rejected = "not_popup_style";
                else
                {
                    var element = WindowFromHandle(candidate.Handle, probeTreeRoot: true);
                    if (IsDecoration(candidate, element)) rejected = "decoration";
                    else if (IsModal(element)) rejected = "modal";
                    else if (candidate.Title.Length != 0 && (extendedStyle & ToolWindowStyle) == 0 &&
                        element.ControlType is not (ControlType.Menu or ControlType.Pane))
                        rejected = "ordinary_window";
                    else
                    {
                        scope.consideredPopups.Add(new { window = candidate.Describe(), status = "searched" });
                        yield return new(candidate, element, false);
                        continue;
                    }
                }
            }
            scope.consideredPopups.Add(new { window = candidate.Describe(), status = rejected });
        }
    }

    private static bool Flag(JsonElement args, string name) =>
        args.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);
}

internal sealed class WindowScopeException(string reason, string message) : InvalidOperationException(message)
{
    public string Reason { get; } = reason;
}
