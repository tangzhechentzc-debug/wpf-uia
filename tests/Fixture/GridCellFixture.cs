using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WpfAutomationFixture;

internal sealed class GridCellFixture : Window
{
    private static readonly string[] Columns = ["选择", "工程编号", "工程名称", "控制价(元)", "目标比例(%)", "目标合计(元)"];
    private const string FormulaRowKey = "FORM-01";
    private const string FormulaColumn = "计算基础";
    private const string FormulaValue = "ROUND((A123456789+B123456789+C123456789+D123456789)*1.06,2)+A123456789+B123456789";
    private readonly Grid table = new();
    private readonly List<CheckBox> selected = [];
    private readonly TextBox selectionCount = Status("GridFixture.SelectionCount", "0");
    private readonly TextBox lastEditor = Status("GridFixture.LastEditor", "none");
    private readonly TextBox lastCommit = Status("GridFixture.LastCommit", "none");
    private readonly TextBox lastCommitKey = Status("GridFixture.LastCommitKey", "none");
    private readonly TextBox lastMenu = Status("GridFixture.LastMenu", "none");
    private readonly TextBox lastSelected = Status("GridFixture.LastSelected", "none");
    private TextBox? editor;
    private bool redirectEditor;

    public GridCellFixture()
    {
        Title = "WPF semantic grid-cell fixture";
        Width = 1020;
        Height = 575;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + 24;
        Top = workArea.Top + 24;
        AutomationProperties.SetAutomationId(this, "GridFixture.Main");
        var root = new StackPanel { Margin = new Thickness(15) };
        Content = root;

        foreach (var width in new[] { 55, 100, 190, 125, 120, 145 })
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        for (var column = 0; column < Columns.Length; column++)
            Place(new TextBlock { Text = Columns[column], Background = Brushes.LightBlue, Padding = new Thickness(4) }, 0, column);
        // Keep the header and first data row disjoint after display scaling and UIA rounding.
        table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });
        AddRow("1.1.1", "建筑外立面改造");
        AddRow("1.1.2", "建筑幕墙改造");
        selected[1].IsChecked = true;
        root.Children.Add(table);
        root.Children.Add(new TextBlock { Text = Columns[2] });

        root.Children.Add(selectionCount);
        root.Children.Add(lastEditor);
        root.Children.Add(lastCommit);
        root.Children.Add(lastCommitKey);
        root.Children.Add(lastMenu);
        root.Children.Add(lastSelected);
        root.Children.Add(Button("Shift and widen grid", "GridFixture.Shift", () =>
        {
            table.Margin = new Thickness(58, 25, 0, 0);
            table.ColumnDefinitions[1].Width = new GridLength(157);
        }));
        root.Children.Add(Button("Test next editor outside the target slot", "GridFixture.RedirectEditor",
            () => redirectEditor = true));
        root.Children.Add(Button("Close the test editor", "GridFixture.ResetEditor", CloseEditor));
        root.Children.Add(Button("Add a duplicate key", "GridFixture.DuplicateKey", () => AddRow("1.1.1", "第二个相同编号")));
        AddFormulaRow(root);
        Loaded += (_, _) => Activate();
    }

    private void AddFormulaRow(Panel root)
    {
        var row = new Canvas { Height = 67, Visibility = Visibility.Collapsed };
        TextBlock Cell(string text, int x, int y, int width, Brush background)
        {
            var cell = new TextBlock { Text = text, Width = width, Height = 28, Padding = new Thickness(4), Background = background };
            Canvas.SetLeft(cell, x);
            Canvas.SetTop(cell, y);
            row.Children.Add(cell);
            return cell;
        }

        Cell("公式行标识", 0, 0, 100, Brushes.LightBlue);
        Cell("计算类别", 125, 0, 120, Brushes.LightBlue);
        Cell(FormulaColumn, 270, 0, 80, Brushes.LightBlue);
        Cell("费率(%)", 385, 0, 80, Brushes.LightBlue);
        var anchor = Cell(FormulaRowKey, 0, 32, 100, Brushes.White);
        anchor.Focusable = true;
        var basisType = Cell("人工", 125, 32, 120, Brushes.White);
        var formula = Cell(FormulaValue, 270, 32, 490, Brushes.LightYellow);
        // The right cell covers part of the wide formula's UIA rectangle, as in the real grid.
        var rate = Cell("1.25", 385, 32, 80, Brushes.White);
        AutomationProperties.SetAutomationId(basisType, "GridFixture.FormulaBasisType");
        AutomationProperties.SetAutomationId(formula, "GridFixture.FormulaValue");
        AutomationProperties.SetAutomationId(rate, "GridFixture.FormulaRate");
        var pointerDowns = Status("GridFixture.FormulaPointerDowns", "0");
        int count = 0;
        row.PreviewMouseDown += (_, _) => pointerDowns.Text = (++count).ToString();

        formula.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount != 2) return;
            args.Handled = true;
            var input = new TextBox { Text = formula.Text, Width = 105, Height = 28 };
            AutomationProperties.SetAutomationId(input, "GridFixture.FormulaEditor");
            Canvas.SetLeft(input, 270);
            Canvas.SetTop(input, 32);
            row.Children.Add(input);
            lastEditor.Text = FormulaRowKey + "|" + FormulaColumn;
            row.UpdateLayout();
            input.Focus();
            input.PreviewKeyDown += (_, key) =>
            {
                if (key.Key != Key.Tab) return;
                key.Handled = true;
                formula.Text = input.Text;
                lastCommit.Text = FormulaRowKey + "|" + FormulaColumn + "|" + input.Text;
                lastCommitKey.Text = "Tab";
                row.Children.Remove(input);
                anchor.Focus();
            };
        };

        root.Children.Add(Button("Show oversized formula row", "GridFixture.ShowFormulaRow", () =>
        {
            Height = 665;
            row.Visibility = Visibility.Visible;
        }));
        root.Children.Add(Button("Toggle right neighbor", "GridFixture.ToggleFormulaRate",
            () => rate.Visibility = rate.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible));
        root.Children.Add(pointerDowns);
        root.Children.Add(row);
    }

    private void AddRow(string key, string name)
    {
        int row = table.RowDefinitions.Count;
        table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        var checkbox = new CheckBox { VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6) };
        AutomationProperties.SetName(checkbox, name);
        selected.Add(checkbox);
        checkbox.Checked += (_, _) => UpdateSelection();
        checkbox.Unchecked += (_, _) => UpdateSelection();
        Place(checkbox, row, 0);

        var menu = new ContextMenu();
        var select = new MenuItem { Header = "批量选中" };
        var deselect = new MenuItem { Header = "撤销勾选" };
        select.Click += (_, _) => selected.ForEach(item => item.IsChecked = true);
        deselect.Click += (_, _) => selected.ForEach(item => item.IsChecked = false);
        menu.Items.Add(select);
        menu.Items.Add(deselect);
        menu.Opened += (_, _) => lastMenu.Text = key;
        Place(Text(key, menu, editable: false), row, 1);
        var rowName = Text(name, menu, editable: false);
        rowName.Focusable = true;
        rowName.MouseLeftButtonDown += (_, _) =>
        {
            lastSelected.Text = key;
            rowName.Focus();
        };
        Place(rowName, row, 2);

        for (int column = 3; column < Columns.Length; column++)
        {
            var cell = Text("0.00", menu, editable: true);
            int targetColumn = column;
            cell.MouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount != 2) return;
                args.Handled = true;
                OpenEditor(cell, key, row, targetColumn);
            };
            Place(cell, row, column);
        }
    }

    private void OpenEditor(TextBlock cell, string key, int row, int column)
    {
        CloseEditor();
        var input = new TextBox { Text = cell.Text, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(input, "GridFixture.CellEditor");
        int inputColumn = redirectEditor ? 2 : column;
        redirectEditor = false;
        editor = input;
        Place(input, row, inputColumn);
        lastEditor.Text = key + "|" + Columns[inputColumn];
        table.UpdateLayout();
        input.Focus();
        input.SelectAll();
        void Commit(string trigger)
        {
            if (editor != input) return;
            cell.Text = input.Text;
            lastCommit.Text = key + "|" + Columns[column] + "|" + input.Text;
            lastCommitKey.Text = trigger;
            CloseEditor();
        }
        input.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Tab or Key.Enter)) return;
            args.Handled = true;
            Commit(args.Key == Key.Tab ? "Tab" : "Enter");
        };
        input.LostKeyboardFocus += (_, args) =>
        {
            if (args.NewFocus is TextBlock anchor && Grid.GetRow(anchor) == row && Grid.GetColumn(anchor) == 2)
                Commit("Anchor");
        };
    }

    private void CloseEditor()
    {
        if (editor is not { } current) return;
        editor = null;
        table.Children.Remove(current);
    }

    private void UpdateSelection() => selectionCount.Text = selected.Count(checkbox => checkbox.IsChecked == true).ToString();

    private static TextBlock Text(string text, ContextMenu menu, bool editable) => new()
    {
        Text = text, Background = editable ? Brushes.LightYellow : Brushes.White,
        Padding = new Thickness(4), ContextMenu = menu
    };

    private void Place(UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        table.Children.Add(element);
    }

    private static Button Button(string label, string id, Action action)
    {
        var button = new Button { Content = label, Height = 25 };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBox Status(string id, string text)
    {
        var value = new TextBox { Text = text, IsReadOnly = true };
        AutomationProperties.SetAutomationId(value, id);
        return value;
    }
}
