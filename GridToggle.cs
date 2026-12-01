using System.Drawing;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace WpfAutomationMcp;

public sealed partial class UiaSession
{
    private static bool HasGridArgument(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private object GridToggle(JsonElement args, string action, string rowKey, string? rowName, string column)
    {
        var receipt = gridReceipt = new(action) { toggleStatus = "not_started" };
        if (!args.TryGetProperty("within", out var locator) || locator.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Grid toggle actions require within to identify a unique grid region.");
        if (Flag(args, "activateWindow") || Flag(args, "expandEditor") || Flag(args, "activateOnSingleClick") ||
            new[] { "value", "endRowKey", "commitKey", "commitColumn" }.Any(name => HasGridArgument(args, name)))
            throw new ArgumentException("Grid toggle actions do not accept pointer, range or editor options.");
        bool setting = action == "SetToggle";
        args.TryGetProperty("isChecked", out var requested);
        if (setting ? requested.ValueKind is not (JsonValueKind.True or JsonValueKind.False) : HasGridArgument(args, "isChecked"))
            throw new ArgumentException("SetToggle requires a boolean isChecked, and ReadToggle does not accept it.");

        var root = OperationRoot(args)!;
        var region = ResolveWithin(args, root, locator)!;
        var target = ResolveToggleCell(root, region, rowKey, rowName, column, receipt);
        if (!target.Patterns.Toggle.TryGetPattern(out var toggle))
            throw new WindowScopeException("grid_toggle_pattern_unavailable", "The verified checkbox does not expose TogglePattern.");
        var before = toggle.ToggleState.Value;
        receipt.toggleBefore = before.ToString();
        if (!setting)
        {
            receipt.phase = "complete";
            return new { toggleState = before.ToString(), diagnostics = receipt, scope = Scope };
        }

        var desired = requested.GetBoolean() ? ToggleState.On : ToggleState.Off;
        if (before == desired)
        {
            receipt.toggleStatus = "unchanged";
            receipt.toggleAfter = before.ToString();
            receipt.phase = "complete";
            return new { toggleState = before.ToString(), changed = false, diagnostics = receipt, scope = Scope };
        }
        if (!target.IsEnabled || before == ToggleState.Indeterminate)
            throw new WindowScopeException("grid_toggle_state_unavailable", "A disabled or indeterminate checkbox cannot be set safely.");
        ValidatePin(root.Native.Handle);
        ValidateWithin(target, region);
        receipt.phase = "toggle_cell";
        receipt.toggleStatus = "unknown";
        toggle.Toggle();

        receipt.phase = "verify_toggle";
        var current = ResolveToggleCell(root, region, rowKey, rowName, column, receipt);
        if (!current.Patterns.Toggle.TryGetPattern(out var readback))
            throw new WindowScopeException("grid_toggle_pattern_unavailable", "The updated checkbox does not expose TogglePattern.");
        var after = readback.ToggleState.Value;
        receipt.toggleAfter = after.ToString();
        if (after != desired)
            throw new WindowScopeException("grid_toggle_unverified", "The checkbox did not report the requested state after one Toggle call.");
        receipt.toggleStatus = "applied";
        receipt.phase = "complete";
        return new { toggleState = after.ToString(), changed = true, diagnostics = receipt, scope = Scope };
    }

    private AutomationElement ResolveToggleCell(WindowRoot root, AutomationElement region, string rowKey,
        string? rowName, string column, GridReceipt receipt)
    {
        var (key, header, y, headerCount, headersAboveRowCount) = ResolveRowAndHeader(root,
            VisibleTexts(region, TreeScope.Descendants), rowKey, rowName, column, receipt);
        var boxes = new List<(AutomationElement Element, Rectangle Bounds)>();
        foreach (var box in region.FindAll(TreeScope.Descendants, automation.ConditionFactory.ByControlType(ControlType.CheckBox)))
        {
            if (box.IsOffscreen) continue;
            var bounds = box.BoundingRectangle;
            var centerY = bounds.Top + bounds.Height / 2;
            if (bounds.Width <= 0 || bounds.Height <= 0 || !ContainsX(header.Bounds, CenterX(bounds)) ||
                y < bounds.Top || y >= bounds.Bottom || centerY < key.Bounds.Top || centerY >= key.Bounds.Bottom ||
                ElementTopLevelWindow(box) != root.Native.Handle || boxes.Any(prior => automation.Compare(prior.Element, box))) continue;
            boxes.Add((box, bounds));
            if (boxes.Count == 2) break;
        }
        receipt.resolution = new { key = key.Bounds, header = header.Bounds, cellCount = boxes.Count, headerCount, headersAboveRowCount };
        if (boxes.Count != 1)
            throw new WindowScopeException("grid_toggle_not_unique", "The scoped row and column intersection does not identify a unique visible checkbox.");
        var (target, cellBounds) = boxes[0];
        ValidatePin(root.Native.Handle);
        ValidateWithin(key.Element, region);
        ValidateWithin(header.Element, region);
        ValidateWithin(target, region);
        if (target.IsOffscreen || key.Element.BoundingRectangle != key.Bounds || header.Element.BoundingRectangle != header.Bounds ||
            target.BoundingRectangle != cellBounds)
            throw new WindowScopeException("grid_layout_changed", "The checkbox, row key or column header moved during resolution.");
        return target;
    }
}
