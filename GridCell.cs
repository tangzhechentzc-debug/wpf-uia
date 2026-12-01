using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace WpfAutomationMcp;

public sealed partial class UiaSession
{
    private sealed record GridText(AutomationElement Element, string Text, Rectangle Bounds);
    private sealed record OverflowWitness(GridText LeftHeader, GridText LeftCell, GridText RightHeader,
        GridText RightCell, bool LiveHits);
    private sealed record CellAnchor(GridText Key, GridText Header, GridText Cell, Point Point)
    {
        public OverflowWitness? Overflow { get; init; }
        public bool SingleClickEditor { get; init; }

        public object Describe() => new
        {
            rowKey = Key.Text, column = Header.Text, text = Cell.Text,
            rowBounds = Key.Bounds, headerBounds = Header.Bounds, cellBounds = Cell.Bounds,
            resolvedPoint = Point, overflowProof = Overflow == null ? null : new
            {
                leftHeader = Overflow.LeftHeader.Text, leftPoint = CellPoint(Overflow.LeftHeader, Overflow.LeftCell, Point.Y),
                rightHeader = Overflow.RightHeader.Text, rightPoint = CellPoint(Overflow.RightHeader, Overflow.RightCell, Point.Y),
                neighborProof = Overflow.LiveHits ? "live_hits" : "same_neighbors_after_edit"
            }
        };
    }

    private sealed class GridReceipt(string action)
    {
        public string operationId { get; } = Guid.NewGuid().ToString("N");
        public string action { get; } = action;
        public string phase { get; set; } = "resolve_cell";
        public string pointerStatus { get; set; } = "not_sent";
        public string textWriteStatus { get; set; } = "not_started";
        public string sendStatus { get; set; } = "not_sent";
        public object? before { get; set; }
        public object? after { get; set; }
        public object? editor { get; set; }
        public object? editorContainer { get; set; }
        public string? editorExpandState { get; set; }
        public string? activationMethod { get; set; }
        public string? commitKey { get; set; }
        public string? commitColumn { get; set; }
        public string commitStatus { get; set; } = "not_started";
        public object? resolution { get; set; }
        public object? pointer { get; set; }
        public object? hitTest { get; set; }
        public int cellRefreshCount { get; set; }
        public string? toggleStatus { get; set; }
        public string? toggleBefore { get; set; }
        public string? toggleAfter { get; set; }
    }

    private GridReceipt? gridReceipt;
    internal object? GridDiagnostics => gridReceipt;

    private object GridCell(JsonElement args)
    {
        var action = Text(args, "action") ?? "Read";
        if (action is not ("Read" or "Select" or "DoubleClick" or "Activate" or "Edit" or "OpenContextMenu" or "ReadToggle" or "SetToggle"))
            throw new ArgumentException("action must be Read, Select, DoubleClick, Activate, Edit, OpenContextMenu, ReadToggle or SetToggle.");
        if (!RequestedWindow(args).HasValue) throw new ArgumentException("grid_cell requires an explicit windowHandle.");
        var rowKey = RequiredGridText(args, "rowKey");
        var column = RequiredGridText(args, "column");
        var rowName = Text(args, "rowName");
        if (action is "ReadToggle" or "SetToggle")
            return GridToggle(args, action, rowKey, rowName, column);
        if (HasGridArgument(args, "within") || HasGridArgument(args, "isChecked"))
            throw new ArgumentException("within and isChecked are only supported by grid toggle actions.");
        var text = action == "Edit" ? RequiredGridText(args, "value") : null;
        bool expandEditor = Flag(args, "expandEditor");
        bool singleClickEditor = Flag(args, "activateOnSingleClick");
        if (singleClickEditor && action is not ("Edit" or "Activate"))
            throw new ArgumentException("activateOnSingleClick requires Edit or Activate.");
        if (expandEditor && action != "Activate")
            throw new ArgumentException("expandEditor requires Activate.");
        var commitKey = Text(args, "commitKey") ?? "Tab";
        if (commitKey is not ("Tab" or "Enter"))
            throw new ArgumentException("commitKey must be Tab or Enter.");
        var commitColumn = Text(args, "commitColumn");
        if (commitColumn != null && (action != "Edit" || commitColumn == column || Text(args, "commitKey") != null))
            throw new ArgumentException("commitColumn must be a different column, and cannot be combined with commitKey.");
        var endKey = Text(args, "endRowKey");
        if (endKey != null && action != "OpenContextMenu")
            throw new ArgumentException("endRowKey is only used with OpenContextMenu.");

        var receipt = gridReceipt = new(action)
        {
            commitKey = action == "Edit" && commitColumn == null ? commitKey : null, commitColumn = commitColumn,
            activationMethod = action is "Edit" or "Activate" ? (singleClickEditor ? "single_click" : "double_click") : null
        };
        var root = OperationRoot(args)!;
        if (action != "Read" && Flag(args, "activateWindow"))
            EnsureForeground(root);
        var rows = VisibleTexts(root);
        var target = ResolveCell(root, rows, rowKey, rowName, column, receipt) with { SingleClickEditor = singleClickEditor };
        receipt.before = target.Describe();
        if (action == "Read")
        {
            ValidatePin(root.Native.Handle);
            return new { text = target.Cell.Text, cell = target.Describe(), scope = Scope };
        }

        if (action is "Select" or "DoubleClick")
        {
            receipt.phase = action == "Select" ? "select_cell" : "double_click_cell";
            target = MoveToCurrentCell(root, target, rowKey, rowName, column, receipt);
            receipt.pointerStatus = "unknown";
            if (action == "Select") Mouse.Click(MouseButton.Left);
            else Mouse.DoubleClick(MouseButton.Left);
            receipt.pointerStatus = "sent";
            receipt.phase = "complete";
            return new { cell = target.Describe(), diagnostics = receipt, scope = Scope };
        }

        if (action == "OpenContextMenu")
        {
            if (endKey != null && endKey != rowKey)
            {
                receipt.phase = "select_range";
                var end = ResolveCell(root, rows, endKey, null, column, receipt);
                ValidateHit(root, end);
                MoveToVerifiedCell(root, target);
                receipt.pointerStatus = "unknown";
                try
                {
                    Mouse.Down(MouseButton.Left);
                    FlaUI.Core.Input.Wait.UntilInputIsProcessed();
                    Mouse.MoveTo(end.Point);
                    if (Mouse.Position != end.Point)
                        SetCursorPos(end.Point.X, end.Point.Y);
                    FlaUI.Core.Input.Wait.UntilInputIsProcessed();
                    // Keep the pressed interval free of cross-process UIA calls.
                    var actual = Mouse.Position;
                    receipt.pointer = new { expected = end.Point, actual };
                    if (actual != end.Point || GetForegroundWindow() != root.Native.Handle ||
                        GetAncestor(WindowFromPoint(actual), RootWindow) != root.Native.Handle)
                        throw new WindowScopeException("grid_range_endpoint_changed", "The pressed pointer did not reach the same foreground window and endpoint.");
                }
                finally { Mouse.Up(MouseButton.Left); }
                FlaUI.Core.Input.Wait.UntilInputIsProcessed();
                ValidatePointer(root, end);
                target = end;
            }
            var beforePopup = new PopupExpansion(root.Native.Handle, target.Cell.Element,
                VisibleWindows().Select(w => w.Handle).ToHashSet(), Environment.TickCount64);
            popupExpansion = null;
            receipt.phase = "open_context_menu";
            if (endKey == null || endKey == rowKey)
                target = MoveToCurrentCell(root, target, rowKey, rowName, column, receipt);
            else
                MoveToVerifiedCell(root, target);
            receipt.pointerStatus = "unknown";
            Mouse.Click(MouseButton.Right);
            receipt.pointerStatus = "sent";
            CaptureOpenedPopups(beforePopup with { Source = target.Cell.Element });
            return new { cell = target.Describe(), diagnostics = receipt, scope = Scope };
        }

        var exitCell = commitColumn == null ? null : ResolveCell(root, rows, rowKey, rowName, commitColumn, receipt);
        if (exitCell != null) ValidateHit(root, exitCell);
        receipt.phase = "activate_editor";
        MoveToVerifiedCell(root, target);
        receipt.pointerStatus = "unknown";
        if (singleClickEditor) Mouse.Click(MouseButton.Left);
        else Mouse.DoubleClick(MouseButton.Left);
        receipt.pointerStatus = "sent";
        if (action == "Activate") return ActivateCellEditor(root, target, receipt, expandEditor);
        var timer = Stopwatch.StartNew();
        AutomationElement? editor;
        do
        {
            editor = FindCellEditor(root, target);
            if (editor != null) break;
            Thread.Sleep(35);
        } while (timer.ElapsedMilliseconds < 1500);
        if (editor == null)
            throw new WindowScopeException("grid_editor_unavailable", "A focused editable element anchored to the cell did not appear.");
        receipt.editor = DescribeElement(editor);
        var value = editor.Patterns.Value.Pattern;
        receipt.phase = "write_editor";
        VerifyCellEditor(root, target, editor);
        receipt.textWriteStatus = "unknown";
        value.SetValue(text!);
        receipt.textWriteStatus = "written";

        receipt.phase = "commit_editor";
        if (exitCell != null)
        {
            VerifyCellEditor(root, target, editor);
            MoveToVerifiedCell(root, exitCell);
            VerifyCellEditor(root, target, editor);
            ValidatePointer(root, exitCell);
            receipt.commitStatus = "unknown";
            Mouse.Click(MouseButton.Left);
        }
        else
        {
            VerifyCellEditor(root, target, editor);
            receipt.commitStatus = "unknown";
            receipt.sendStatus = "unknown";
            Keyboard.Type(commitKey == "Tab" ? VirtualKeyShort.TAB : VirtualKeyShort.RETURN);
            receipt.sendStatus = "sent";
        }

        receipt.phase = "readback";
        CellAnchor? after = null;
        timer.Restart();
        do
        {
            ValidatePin(root.Native.Handle);
            if (FindCellEditor(root, target) == null)
            {
                try
                {
                    after = ResolveCell(root, VisibleTexts(root), rowKey, rowName, column, receipt, target);
                    if (after.Cell.Text != target.Cell.Text || after.Cell.Text == text) break;
                }
                catch (WindowScopeException ex) when (ex.Reason == "grid_cell_not_unique") { }
                catch (Exception ex) when (WindowProbeTimedOut(ex) || WindowElementUnavailable(ex)) { }
            }
            Thread.Sleep(50);
        } while (timer.ElapsedMilliseconds < 1800);
        if (after == null)
            throw new WindowScopeException("grid_commit_unverified", "The input API completed, but a closed editor and cell readback could not be verified.");
        receipt.after = after.Describe();
        receipt.commitStatus = "read_back";
        receipt.phase = "complete";
        return new { text = after.Cell.Text, changed = after.Cell.Text != target.Cell.Text, diagnostics = receipt, scope = Scope };
    }

    private object ActivateCellEditor(WindowRoot root, CellAnchor target, GridReceipt receipt, bool expandEditor)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var focus = FindCellFocus(root, target);
            if (focus != null)
            {
                var combo = FindCellCombo(root, target, focus);
                if (combo != null || !expandEditor && IsWritableCellEdit(focus))
                {
                    receipt.editor = DescribeElement(focus);
                    receipt.editorContainer = combo == null ? null : DescribeElement(combo);
                    if (expandEditor) ExpandCellCombo(root, target, focus, combo!, receipt);
                    else VerifyActivatedCell(root, target, focus, combo);
                    receipt.phase = "complete";
                    return new { cell = target.Describe(), diagnostics = receipt, scope = Scope };
                }
            }
            Thread.Sleep(35);
        } while (timer.ElapsedMilliseconds < 1500);
        throw new WindowScopeException("grid_editor_unavailable", "The expected focused editor anchored to the cell did not appear.");
    }

    private AutomationElement? FindCellCombo(WindowRoot root, CellAnchor target, AutomationElement focus)
    {
        var walker = automation.TreeWalkerFactory.GetRawViewWalker();
        var current = focus;
        for (int depth = 0; current != null && depth < 8 && current.ControlType != ControlType.Window;
             depth++, current = walker.GetParent(current))
        {
            if (current.ControlType == ControlType.ComboBox)
                return current.Properties.ProcessId.ValueOrDefault == ProcessId && current.IsEnabled && !current.IsOffscreen &&
                    current.BoundingRectangle.Contains(target.Point) && ElementTopLevelWindow(current) == root.Native.Handle &&
                    current.Patterns.ExpandCollapse.IsSupported ? current : null;
        }
        return null;
    }

    private void VerifyActivatedCell(WindowRoot root, CellAnchor target, AutomationElement focus, AutomationElement? combo)
    {
        ValidatePin(root.Native.Handle);
        var current = FindCellFocus(root, target);
        if (current == null || !automation.Compare(current, focus) ||
            (combo == null ? !IsWritableCellEdit(current) :
                FindCellCombo(root, target, current) is not { } container || !automation.Compare(container, combo)) ||
            GetForegroundWindow() != root.Native.Handle)
            throw new WindowScopeException("grid_editor_focus_changed", "The exact cell editor and requested foreground window must remain active.");
    }

    private void ExpandCellCombo(WindowRoot root, CellAnchor target, AutomationElement focus,
        AutomationElement combo, GridReceipt receipt)
    {
        receipt.phase = "expand_editor";
        var expansion = combo.Patterns.ExpandCollapse.Pattern;
        if (expansion.ExpandCollapseState.Value != ExpandCollapseState.Expanded)
        {
            var before = new PopupExpansion(root.Native.Handle, combo, VisibleWindows().Select(w => w.Handle).ToHashSet(),
                Environment.TickCount64);
            VerifyActivatedCell(root, target, focus, combo);
            popupExpansion = null;
            receipt.editorExpandState = "unknown";
            expansion.Expand();
            CaptureOpenedPopups(before);
        }
        else VerifyActivatedCell(root, target, focus, combo);
        var observed = expansion.ExpandCollapseState.Value;
        receipt.editorExpandState = observed.ToString();
        if (observed != ExpandCollapseState.Expanded)
            throw new WindowScopeException("grid_editor_expand_unverified", "The cell editor did not report an expanded dropdown.");
    }

    private object ReadGridColumn(JsonElement args)
    {
        if (!RequestedWindow(args).HasValue)
            throw new ArgumentException("read_grid_column requires an explicit windowHandle.");
        var root = OperationRoot(args)!;
        var header = FindInRoots(args, root, out _, out var within)!;
        if (header.ControlType != ControlType.Text)
            throw new WindowScopeException("grid_header_invalid", "The column header must be a visible UIA Text element.");
        var parent = automation.TreeWalkerFactory.GetRawViewWalker().GetParent(header);
        if (parent == null || ElementTopLevelWindow(parent) != root.Native.Handle)
            throw new WindowScopeException("grid_header_invalid", "The column header has no parent in the requested window.");
        var bounds = header.BoundingRectangle;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new WindowScopeException("grid_header_invalid", "The column header has no visible bounds.");
        var column = VisibleTexts(parent, TreeScope.Children)
            .Where(cell => cell.Text.Length != 0 && cell.Bounds.Top >= bounds.Bottom &&
                ContainsX(bounds, CenterX(cell.Bounds)))
            .OrderBy(cell => cell.Bounds.Top).Take(121).ToArray();
        for (int i = 1; i < column.Length; i++)
            if (column[i - 1].Bounds.Bottom > column[i].Bounds.Top)
                throw new WindowScopeException("grid_cell_not_unique", "The column contains overlapping row candidates.");
        var scrollbars = parent.FindAll(TreeScope.Children, automation.ConditionFactory.ByControlType(ControlType.ScrollBar))
            .Take(8).Select(bar =>
            {
                bar.Patterns.RangeValue.TryGetPattern(out var range);
                return new { automationId = bar.AutomationId, enabled = bar.IsEnabled, offscreen = bar.IsOffscreen,
                    minimum = range?.Minimum.Value, maximum = range?.Maximum.Value, value = range?.Value.Value };
            }).ToArray();
        ValidatePin(root.Native.Handle);
        ValidateWithin(header, within);
        if (header.BoundingRectangle != bounds || header.IsOffscreen)
            throw new WindowScopeException("grid_layout_changed", "The column header moved during the read.");
        return new { cells = column.Take(120).Select(cell => new { text = cell.Text, y = cell.Bounds.Top }).ToArray(),
            truncated = column.Length > 120, scrollbars, scope = Scope };
    }

    private List<GridText> VisibleTexts(WindowRoot root) => VisibleTexts(root.Element, TreeScope.Descendants);

    private List<GridText> VisibleTexts(AutomationElement root, TreeScope treeScope)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        var props = automation.PropertyLibrary.Element;
        cache.Add(props.Name);
        cache.Add(props.IsOffscreen);
        cache.Add(props.IsPassword);
        cache.Add(props.BoundingRectangle);
        using var cached = cache.Activate();
        return root.FindAll(treeScope, automation.ConditionFactory.ByControlType(ControlType.Text))
            .Where(e => !e.Properties.IsOffscreen.ValueOrDefault && !e.Properties.IsPassword.ValueOrDefault)
            .Select(e => new GridText(e, e.Properties.Name.ValueOrDefault ?? "", e.Properties.BoundingRectangle.ValueOrDefault))
            .Where(e => e.Bounds.Width > 0 && e.Bounds.Height > 0)
            .ToList();
    }

    private CellAnchor ResolveCell(WindowRoot root, List<GridText> texts, string rowKey, string? rowName,
        string column, GridReceipt receipt, CellAnchor? edited = null)
    {
        var (key, header, y, headerCount, headersAboveRowCount) = ResolveRowAndHeader(root, texts, rowKey, rowName, column, receipt);
        bool InColumn(GridText node)
        {
            if (ContainsX(header.Bounds, CenterX(node.Bounds))) return true;
            return node == key && ContainsX(node.Bounds, CenterX(header.Bounds));
        }
        var row = texts.Where(node => node.Bounds.Top <= y && y < node.Bounds.Bottom).ToArray();
        var cells = row.Where(InColumn)
            .Where(node => ElementTopLevelWindow(node.Element) == root.Native.Handle).ToArray();
        receipt.resolution = new
        {
            key = key.Bounds, header = header.Bounds, cellCount = cells.Length, headerCount, headersAboveRowCount,
            rowBounds = row.OrderBy(node => node.Bounds.Left).Take(24).Select(node => node.Bounds).ToArray()
        };
        if (cells.Length == 1)
            return new(key, header, cells[0], CellPoint(header, cells[0], y));
        if (cells.Length == 0 && ResolveOverflowCell(root, texts, row, key, header, y, edited) is { } overflow)
            return overflow;
        throw new WindowScopeException("grid_cell_not_unique", "The visible row and header intersection does not identify a unique text cell.");
    }

    private (GridText Key, GridText Header, int Y, int HeaderCount, int HeadersAboveRowCount) ResolveRowAndHeader(
        WindowRoot root, List<GridText> texts, string rowKey, string? rowName, string column, GridReceipt receipt)
    {
        var keys = texts.Where(node => node.Text == rowKey).ToArray();
        var headers = texts.Where(node => node.Text == column).ToArray();
        receipt.resolution = new { keyCount = keys.Length, headerCount = headers.Length };
        if (keys.Length != 1 || headers.Length == 0 || ElementTopLevelWindow(keys[0].Element) != root.Native.Handle)
            throw new WindowScopeException("grid_anchor_not_unique", "Visible row key and column header must each match once in the requested window.");
        var key = keys[0];
        var headersInWindow = headers.Where(node => ElementTopLevelWindow(node.Element) == root.Native.Handle).ToArray();
        var headersAboveRow = headersInWindow.Where(node => node.Bounds.Bottom <= key.Bounds.Top).ToArray();
        receipt.resolution = new { keyCount = keys.Length, headerCount = headers.Length, headersAboveRowCount = headersAboveRow.Length };
        if (headersInWindow.Length == 0 || headersAboveRow.Length > 1)
            throw new WindowScopeException("grid_anchor_not_unique", "The column header must match once above the unique row in the requested window.");
        if (headersAboveRow.Length == 0)
            throw new WindowScopeException("grid_row_not_below_header", "The row key is not below the column header.");
        var header = headersAboveRow[0];
        int y = key.Bounds.Top + key.Bounds.Height / 2;
        bool OnRow(GridText node) => node.Bounds.Top <= y && y < node.Bounds.Bottom;
        if (rowName != null && texts.Count(node => node.Text == rowName && OnRow(node) &&
            ElementTopLevelWindow(node.Element) == root.Native.Handle) != 1)
            throw new WindowScopeException("grid_row_name_mismatch", "The row name was not unique alongside the row key.");
        return (key, header, y, headers.Length, headersAboveRow.Length);
    }

    private CellAnchor? ResolveOverflowCell(WindowRoot root, List<GridText> texts, GridText[] row,
        GridText key, GridText header, int y, CellAnchor? edited)
    {
        int headerY = header.Bounds.Top + header.Bounds.Height / 2;
        var headerBand = texts.Where(node => node.Bounds.Top <= headerY && headerY < node.Bounds.Bottom);
        var left = headerBand.Where(node => node.Bounds.Right <= header.Bounds.Left)
            .OrderByDescending(node => node.Bounds.Right).Take(2).ToArray();
        var right = headerBand.Where(node => node.Bounds.Left >= header.Bounds.Right)
            .OrderBy(node => node.Bounds.Left).Take(2).ToArray();
        if (left.Length == 0 || right.Length == 0 ||
            left.Length == 2 && left[0].Bounds.Right == left[1].Bounds.Right ||
            right.Length == 2 && right[0].Bounds.Left == right[1].Bounds.Left)
            return null;

        var before = NeighborCell(left[0]);
        var after = NeighborCell(right[0]);
        if (before == null || after == null || automation.Compare(before.Element, after.Element)) return null;
        // C1 may recreate the edited Text above its neighbors. Only this edit's readback can reuse earlier hit evidence.
        bool liveHits = MatchesHit(left[0], before) && MatchesHit(right[0], after);
        if (!liveHits && !(edited?.Overflow is { LiveHits: true } prior && SamePeer(edited.Key, key) && SamePeer(edited.Header, header) &&
            SamePeer(prior.LeftHeader, left[0]) && SamePeer(prior.LeftCell, before) &&
            SamePeer(prior.RightHeader, right[0]) && SamePeer(prior.RightCell, after))) return null;
        var point = new Point(CenterX(header.Bounds), y);
        var hit = HitInGridWindow(root, point);
        if (hit == null || automation.Compare(hit, before.Element) || automation.Compare(hit, after.Element)) return null;
        var candidates = row.Where(node => node.Bounds.Left >= before.Bounds.Right &&
            ContainsX(node.Bounds, point.X) && CenterX(node.Bounds) >= header.Bounds.Right &&
            automation.Compare(node.Element, hit)).ToArray();
        if (candidates.Length != 1 || ElementTopLevelWindow(candidates[0].Element) != root.Native.Handle ||
            !liveHits && candidates[0].Bounds.Left != edited!.Cell.Bounds.Left) return null;
        return new(key, header, candidates[0], point) { Overflow = new(left[0], before, right[0], after, liveHits) };

        GridText? NeighborCell(GridText heading)
        {
            if (ElementTopLevelWindow(heading.Element) != root.Native.Handle) return null;
            var matches = row.Where(node => ContainsX(heading.Bounds, CenterX(node.Bounds))).ToArray();
            if (matches.Length != 1 || ElementTopLevelWindow(matches[0].Element) != root.Native.Handle) return null;
            return matches[0];
        }

        bool MatchesHit(GridText heading, GridText cell) =>
            HitInGridWindow(root, CellPoint(heading, cell, y)) is { } actual && automation.Compare(actual, cell.Element);
        bool SamePeer(GridText previous, GridText current) => previous.Bounds == current.Bounds &&
            previous.Text == current.Text && automation.Compare(previous.Element, current.Element);
    }

    private AutomationElement? HitInGridWindow(WindowRoot root, Point point) =>
        GetAncestor(WindowFromPoint(point), RootWindow) == root.Native.Handle ? automation.FromPoint(point) : null;

    private static bool ContainsX(Rectangle bounds, int x) => bounds.Left <= x && x < bounds.Right;
    private static int CenterX(Rectangle bounds) => bounds.Left + bounds.Width / 2;
    private static Point CellPoint(GridText heading, GridText cell, int y)
    {
        int left = Math.Max(cell.Bounds.Left, heading.Bounds.Left);
        int right = Math.Min(cell.Bounds.Right, heading.Bounds.Right);
        return new(left + (right - left) / 2, y);
    }

    private void MoveToVerifiedCell(WindowRoot root, CellAnchor cell)
    {
        ValidateHit(root, cell);
        if (!SetCursorPos(cell.Point.X, cell.Point.Y))
            throw new WindowScopeException("grid_pointer_unavailable", "The cursor could not be placed at the verified cell.");
        ValidatePointer(root, cell);
    }

    private CellAnchor MoveToCurrentCell(WindowRoot root, CellAnchor target, string rowKey, string? rowName,
        string column, GridReceipt receipt)
    {
        while (true)
        {
            try
            {
                MoveToVerifiedCell(root, target);
                return target;
            }
            catch (WindowScopeException ex) when (receipt.cellRefreshCount < 2 &&
                ex.Reason is "grid_layout_changed" or "grid_pointer_mismatch")
            {
                // Hover can replace virtualized UIA peers. Re-resolve the exact cell before sending input.
                receipt.cellRefreshCount++;
                target = ResolveCell(root, VisibleTexts(root), rowKey, rowName, column, receipt);
                receipt.before = target.Describe();
                receipt.hitTest = null;
            }
        }
    }

    private void ValidatePointer(WindowRoot root, CellAnchor cell)
    {
        for (int checks = 1; checks <= 3; checks++)
        {
            var actual = Mouse.Position;
            gridReceipt!.pointer = new { expected = cell.Point, actual, checks };
            if (!cell.Cell.Bounds.Contains(actual))
                throw new WindowScopeException("grid_pointer_mismatch", "The pointer is outside the current verified cell.");
            ValidateHit(root, cell, actual);
            var current = Mouse.Position;
            if (current == actual) return;
            gridReceipt.pointer = new { expected = cell.Point, actual, current, checks };
        }
        throw new WindowScopeException("grid_pointer_mismatch", "The pointer did not settle while verifying the actual hit.");
    }

    private void ValidateHit(WindowRoot root, CellAnchor anchor, Point? actual = null)
    {
        var handle = root.Native.Handle;
        var point = actual ?? anchor.Point;
        ValidatePin(handle);
        var foreground = GetForegroundWindow();
        var hitWindow = GetAncestor(WindowFromPoint(point), RootWindow);
        if (foreground != handle || hitWindow != handle)
        {
            gridReceipt!.hitTest = new { foreground = foreground.ToInt64(), hitWindow = hitWindow.ToInt64() };
            throw new WindowScopeException("grid_window_not_foreground", "The cell point is not inside the foreground requested window.");
        }
        var key = anchor.Key.Element.BoundingRectangle;
        var header = anchor.Header.Element.BoundingRectangle;
        var cell = anchor.Cell.Element.BoundingRectangle;
        if (key != anchor.Key.Bounds || header != anchor.Header.Bounds || cell != anchor.Cell.Bounds)
        {
            gridReceipt!.hitTest = new { key, header, cell, foreground = foreground.ToInt64(), hitWindow = hitWindow.ToInt64() };
            throw new WindowScopeException("grid_layout_changed", "The row or column moved after resolution.");
        }
        var hit = automation.FromPoint(point);
        // A virtualized TextBlock may get a new peer between tree lookup and point lookup.
        var sameCell = hit != null && (automation.Compare(hit, anchor.Cell.Element) ||
            hit.ControlType == ControlType.Text && hit.Properties.ProcessId.ValueOrDefault == root.Native.Pid &&
            hit.Properties.Name.ValueOrDefault == anchor.Cell.Text && hit.BoundingRectangle == anchor.Cell.Bounds &&
            ElementTopLevelWindow(hit) == handle);
        foreground = GetForegroundWindow();
        hitWindow = GetAncestor(WindowFromPoint(point), RootWindow);
        if (!sameCell || foreground != handle || hitWindow != handle)
        {
            gridReceipt!.hitTest = new { foreground = foreground.ToInt64(),
                element = hit == null ? null : DescribeElement(hit), bounds = hit?.BoundingRectangle };
            throw new WindowScopeException("grid_hit_test_mismatch", "UIA hit testing did not return the same resolved cell.");
        }
    }

    private AutomationElement? FindCellEditor(WindowRoot root, CellAnchor target)
    {
        var focus = FindCellFocus(root, target);
        return focus != null && IsWritableCellEdit(focus) ? focus : null;
    }

    private static bool IsWritableCellEdit(AutomationElement focus) =>
        focus.ControlType == ControlType.Edit && focus.Patterns.Value.TryGetPattern(out var value) && !value.IsReadOnly.Value;

    private AutomationElement? FindCellFocus(WindowRoot root, CellAnchor target)
    {
        var focus = automation.FocusedElement();
        if (focus == null || focus.Properties.ProcessId.ValueOrDefault != ProcessId ||
            ElementTopLevelWindow(focus) != root.Native.Handle || !focus.Properties.HasKeyboardFocus.ValueOrDefault)
            return null;
        var bounds = focus.BoundingRectangle;
        if (bounds.Contains(target.Point)) return focus;
        // A one-click template can replace the old display point with a sibling button.
        var columnPoint = new Point(CenterX(target.Header.Bounds), target.Point.Y);
        return target.SingleClickEditor && bounds.Contains(columnPoint) &&
            HitInGridWindow(root, columnPoint) is { } actual && automation.Compare(actual, focus) ? focus : null;
    }

    private void VerifyCellEditor(WindowRoot root, CellAnchor target, AutomationElement editor)
    {
        ValidatePin(root.Native.Handle);
        var current = FindCellEditor(root, target);
        if (current == null || !automation.Compare(current, editor) || GetForegroundWindow() != root.Native.Handle)
            throw new WindowScopeException("grid_editor_focus_changed", "The exact cell editor and requested foreground window must remain active.");
    }

    private static string RequiredGridText(JsonElement args, string name)
    {
        var value = Text(args, name);
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{name} is required.");
        return value;
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
