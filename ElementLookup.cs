using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;

namespace WpfAutomationMcp;

public sealed partial class UiaSession
{
    private static bool HasLocator(JsonElement args) =>
        Text(args, "automationId") != null || Text(args, "name") != null || Text(args, "controlType") != null;

    private static bool RawView(JsonElement args)
    {
        var view = Text(args, "view");
        if (view == null || view.Equals("Control", StringComparison.OrdinalIgnoreCase)) return false;
        if (view.Equals("Raw", StringComparison.OrdinalIgnoreCase)) return true;
        throw new ArgumentException("view must be Control or Raw.");
    }

    private ConditionBase Locator(JsonElement args, bool controlOnly)
    {
        string? id = Text(args, "automationId"), name = Text(args, "name"), typeName = Text(args, "controlType");
        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Supply AutomationId or exact Name; unqualified actions are forbidden.");
        var conditions = new List<ConditionBase>();
        var cf = automation.ConditionFactory;
        if (!string.IsNullOrWhiteSpace(id)) conditions.Add(cf.ByAutomationId(id));
        if (!string.IsNullOrWhiteSpace(name)) conditions.Add(cf.ByName(name));
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            if (!Enum.TryParse<ControlType>(typeName, true, out var type) || !Enum.IsDefined(type))
                throw new ArgumentException("Invalid ControlType: " + typeName);
            conditions.Add(cf.ByControlType(type));
        }
        if (controlOnly) conditions.Add(new PropertyCondition(automation.PropertyLibrary.Element.IsControlElement, true));
        return conditions.Aggregate((left, right) => left.And(right));
    }

    private static object DescribeElement(AutomationElement element) => new
    {
        AutomationId = Clip(element.Properties.AutomationId.ValueOrDefault, 120),
        Name = element.Properties.IsPassword.ValueOrDefault ? "[redacted]" : Clip(element.Properties.Name.ValueOrDefault, 160),
        ClassName = Clip(element.Properties.ClassName.ValueOrDefault, 120),
        ControlType = element.ControlType.ToString(),
        IsOffscreen = element.IsOffscreen
    };

    private AutomationElement? Find(JsonElement args, out WindowRoot root, out WindowRoot matched,
        out AutomationElement? within)
    {
        root = OperationRoot(args)!;
        return FindInRoots(args, root, out matched, out within);
    }

    private AutomationElement? FindInRoots(JsonElement args, WindowRoot root, out WindowRoot matched,
        out AutomationElement? within, bool includeOffscreen = false, bool controlOnly = false, bool optional = false)
    {
        var condition = Locator(args, controlOnly);
        var evidence = scope!;
        evidence.view ??= controlOnly ? "Control" : "Raw";
        var matches = new List<(AutomationElement Element, WindowRoot Scope)>();
        int offscreen = 0, outsideWindow = 0;
        bool pinned = RequestedWindow(args).HasValue;
        matched = root;
        within = null;
        if (args.TryGetProperty("within", out var locator) && locator.ValueKind != JsonValueKind.Null)
        {
            within = ResolveWithin(args, root, locator, optional);
            if (within == null) return null;
        }

        void Search(WindowRoot candidate, AutomationElement start, TreeScope searchScope)
        {
            foreach (var element in start.FindAll(searchScope, condition))
            {
                if (!includeOffscreen && element.IsOffscreen) { offscreen++; continue; }
                // UIA can project an owned HWND into the owner's Raw subtree.
                if (pinned && ElementTopLevelWindow(element) != candidate.Native.Handle) { outsideWindow++; continue; }
                if (!matches.Any(prior => automation.Compare(prior.Element, element)))
                    matches.Add((element, candidate));
                if (matches.Count == 2)
                {
                    evidence.candidateCountTruncated = true;
                    break;
                }
            }
        }

        Search(root, within ?? root.Element, within == null ? TreeScope.Subtree : TreeScope.Descendants);
        if (matches.Count == 0 && within == null)
        {
            foreach (var popup in PopupRoots(args, root))
            {
                Search(popup, popup.Element, TreeScope.Subtree);
                if (matches.Count == 2) break;
            }
        }
        else if (Flag(args, "includeOwnedPopups"))
            evidence.popupSearch = "primary_root_matched";

        evidence.candidateCount = matches.Count;
        evidence.offscreenCount = offscreen;
        evidence.outsideWindowCount = outsideWindow;
        if (matches.Count > 1)
            throw new WindowScopeException("ambiguous_locator", "Ambiguous locator. Add a unique AutomationId, exact Name or ControlType; no action was performed.");
        if (matches.Count == 0)
        {
            if (optional) return null;
            throw new WindowScopeException("element_not_found", "Element not found in active window scope.");
        }
        var result = matches[0];
        matched = result.Scope;
        evidence.matchedRoot = matched.Native.Describe();
        return result.Element;
    }

    private AutomationElement? ResolveWithin(JsonElement args, WindowRoot root, JsonElement locator, bool optional = false)
    {
        if (locator.ValueKind != JsonValueKind.Object || !RequestedWindow(args).HasValue || Flag(args, "includeOwnedPopups"))
            throw new ArgumentException("within requires an explicit windowHandle and cannot be combined with includeOwnedPopups.");
        var containers = new List<AutomationElement>();
        foreach (var element in root.Element.FindAll(TreeScope.Descendants, Locator(locator, false)))
        {
            if (element.IsOffscreen || ElementTopLevelWindow(element) != root.Native.Handle ||
                containers.Any(prior => automation.Compare(prior, element))) continue;
            containers.Add(element);
            if (containers.Count == 2) break;
        }
        scope!.withinCandidateCount = containers.Count;
        if (containers.Count == 0)
        {
            if (optional) return null;
            throw new WindowScopeException("ancestor_not_found", "No visible element matches within in the requested window.");
        }
        if (containers.Count > 1)
            throw new WindowScopeException("ambiguous_ancestor", "More than one visible element matches within in the requested window.");
        scope.withinElement = DescribeElement(containers[0]);
        return containers[0];
    }

    private void ValidateWithin(AutomationElement element, AutomationElement? within)
    {
        if (within == null) return;
        var walker = automation.TreeWalkerFactory.GetRawViewWalker();
        var parent = walker.GetParent(element);
        for (int depth = 0; parent != null && depth < 48; depth++, parent = walker.GetParent(parent))
        {
            if (automation.Compare(parent, within) && !within.IsOffscreen) return;
        }
        throw new WindowScopeException("ancestor_scope_changed", "The target is no longer inside the visible within container.");
    }

    private enum ElementAction { Auto, Invoke, Toggle, Select, Expand, Collapse, PointerClick }

    private object Click(JsonElement args)
    {
        var actionName = Text(args, "action") ?? "Auto";
        if (!Enum.TryParse<ElementAction>(actionName, true, out var action) || !Enum.IsDefined(action) ||
            !actionName.Equals(action.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("action must be Auto, Invoke, Toggle, Select, Expand, Collapse or PointerClick.");
        if (action == ElementAction.PointerClick &&
            (!RequestedWindow(args).HasValue || Flag(args, "includeOwnedPopups") || Flag(args, "trackPopup")))
            throw new ArgumentException("PointerClick requires an explicit windowHandle without popup search or tracking.");
        var element = Find(args, out var root, out var matched, out var within)!;
        if (!element.IsEnabled) throw new InvalidOperationException("Element is disabled.");
        if (action == ElementAction.PointerClick)
            return PointerClickElement(args, root, matched, element, within);

        var invoke = element.Patterns.Invoke;
        var toggle = element.Patterns.Toggle;
        var selection = element.Patterns.SelectionItem;
        var expansion = element.Patterns.ExpandCollapse;
        bool automatic = action == ElementAction.Auto;
        if (Flag(args, "trackPopup") && (action != ElementAction.Invoke || !RequestedWindow(args).HasValue))
            throw new ArgumentException("trackPopup requires action Invoke and an explicit windowHandle.");
        if (automatic)
        {
            if (invoke.IsSupported) action = ElementAction.Invoke;
            else if (toggle.IsSupported) action = ElementAction.Toggle;
            else if (selection.IsSupported) action = ElementAction.Select;
            else if (expansion.TryGetPattern(out var current))
                action = current.ExpandCollapseState.Value == ExpandCollapseState.Expanded ? ElementAction.Collapse : ElementAction.Expand;
        }

        var observePopup = RequestedWindow(args).HasValue && (action == ElementAction.Expand ||
            action == ElementAction.Invoke && Flag(args, "trackPopup"));
        PopupExpansion? before = observePopup
            ? new(root.Native.Handle, element, VisibleWindows().Select(w => w.Handle).ToHashSet(), Environment.TickCount64)
            : null;
        ValidateActionRoot(args, root, matched);
        ValidateWithin(element, within);
        string used;
        string? state = null;
        if (action == ElementAction.Invoke && invoke.TryGetPattern(out var invoker))
        {
            if (observePopup) popupExpansion = null;
            invoker.Invoke();
            if (before != null) CaptureOpenedPopups(before);
            used = "Invoke";
        }
        else if (action == ElementAction.Toggle && toggle.TryGetPattern(out var toggler))
        {
            toggler.Toggle();
            used = "Toggle";
        }
        else if (action == ElementAction.Select && selection.TryGetPattern(out var selector))
        {
            if (automatic || !selector.IsSelected.Value) selector.Select();
            used = "SelectionItem";
        }
        else if (action is ElementAction.Expand or ElementAction.Collapse && expansion.TryGetPattern(out var expand))
        {
            var desired = action == ElementAction.Expand ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            var existing = expand.ExpandCollapseState.Value;
            if (existing != desired)
            {
                if (existing == ExpandCollapseState.LeafNode)
                    throw new NotSupportedException("The element reports a leaf ExpandCollapse state.");
                if (action == ElementAction.Expand)
                {
                    if (observePopup) popupExpansion = null;
                    expand.Expand();
                    if (before != null) CaptureOpenedPopups(before);
                }
                else
                {
                    if (popupExpansion is { } tracked && automation.Compare(element, tracked.Source)) popupExpansion = null;
                    expand.Collapse();
                }
            }
            var polled = Stopwatch.StartNew();
            var observed = expand.ExpandCollapseState.Value;
            while (observed != desired && polled.ElapsedMilliseconds < 500)
            {
                Thread.Sleep(35);
                observed = expand.ExpandCollapseState.Value;
            }
            state = observed.ToString();
            used = "ExpandCollapse";
        }
        else
        {
            var supported = string.Join(", ", element.GetSupportedPatterns().Select(p => p.Name));
            throw new NotSupportedException($"No actionable UIA pattern for action {action}. Supported patterns: {supported}.");
        }
        return new { pattern = used, action = action.ToString(), actionCompleted = true, expandCollapseState = state, scope = Scope };
    }

    private object PointerClickElement(JsonElement args, WindowRoot root, WindowRoot matched,
        AutomationElement element, AutomationElement? within)
    {
        scope!.pointerStatus = "not_sent";
        EnsureForeground(root);
        ValidateActionRoot(args, root, matched);
        ValidateWithin(element, within);
        var bounds = element.BoundingRectangle;
        if (element.IsOffscreen || !element.IsEnabled || bounds.Width <= 0 || bounds.Height <= 0)
            throw new WindowScopeException("pointer_target_unavailable", "The target is not a visible enabled element with bounds.");
        if (!element.TryGetClickablePoint(out var point))
            point = new(CenterX(bounds), bounds.Top + bounds.Height / 2);
        var handle = root.Native.Handle;
        if (!bounds.Contains(point) || GetForegroundWindow() != handle ||
            GetAncestor(WindowFromPoint(point), RootWindow) != handle || !SetCursorPos(point.X, point.Y))
            throw new WindowScopeException("pointer_target_unavailable", "The target point is not reachable in the requested foreground window.");
        for (int checks = 1; checks <= 3; checks++)
        {
            var actual = Mouse.Position;
            var hit = bounds.Contains(actual) ? automation.FromPoint(actual) : null;
            if (hit == null || !automation.Compare(hit, element) || !element.IsEnabled || element.IsOffscreen ||
                element.BoundingRectangle != bounds || GetAncestor(WindowFromPoint(actual), RootWindow) != handle ||
                GetForegroundWindow() != handle)
                throw new WindowScopeException("pointer_hit_test_mismatch", "The foreground, layout or exact UIA target changed before the click.");
            if (Mouse.Position != actual) continue;
            scope.pointerStatus = "unknown";
            Mouse.Click(MouseButton.Left);
            scope.pointerStatus = "sent";
            return new { pattern = "VerifiedPointer", action = "PointerClick", actionCompleted = true, scope = Scope };
        }
        throw new WindowScopeException("pointer_hit_test_mismatch", "The pointer did not settle over the verified element.");
    }
}
