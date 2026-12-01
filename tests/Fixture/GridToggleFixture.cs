using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WpfAutomationFixture;

internal sealed class GridToggleFixture : Window
{
    private readonly TextBox witness = new() { IsReadOnly = true };
    private readonly CheckBox target = CreateBox(true);
    private readonly CheckBox neighbor = CreateBox(true);
    private readonly CheckBox fee = CreateBox(true);
    private int changes;

    public GridToggleFixture()
    {
        Title = "WPF scoped grid toggle fixture";
        Width = 560;
        Height = 410;
        AutomationProperties.SetAutomationId(this, "ToggleFixture.Main");
        AutomationProperties.SetAutomationId(witness, "ToggleFixture.Witness");
        var root = new StackPanel { Margin = new Thickness(18) };
        Content = root;
        root.Children.Add(new GroupBox { Header = "费用选择", Content = Table(("1.1.3", "建筑灯光亮化改造", fee)) });
        var range = Table(("1.1.3", "建筑灯光亮化改造", target), ("1.1.4", "相邻工程", neighbor),
            ("1.1.5", "三态工程", CreateBox(null)));
        root.Children.Add(new GroupBox { Header = "应用范围", Content = range });
        var duplicate = new Button { Content = "Duplicate the target checkbox" };
        AutomationProperties.SetAutomationId(duplicate, "ToggleFixture.DuplicateCell");
        duplicate.Click += (_, _) => Place(range, CreateBox(false), 1, 0);
        root.Children.Add(duplicate);
        root.Children.Add(witness);
        foreach (var box in new[] { target, neighbor, fee })
        {
            box.Checked += (_, _) => UpdateWitness();
            box.Unchecked += (_, _) => UpdateWitness();
        }
        WriteWitness();
    }

    private static Grid Table(params (string Code, string Name, CheckBox Box)[] rows)
    {
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var width in new[] { 70, 85, 230 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        for (var i = 0; i <= rows.Length; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        Place(grid, Label("选择"), 0, 0);
        Place(grid, Label("编号"), 0, 1);
        Place(grid, Label("工程名称"), 0, 2);
        for (var i = 0; i < rows.Length; i++)
        {
            Place(grid, rows[i].Box, i + 1, 0);
            Place(grid, Label(rows[i].Code), i + 1, 1);
            Place(grid, Label(rows[i].Name), i + 1, 2);
        }
        return grid;
    }

    private static TextBlock Label(string text) => new()
        { Text = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private static CheckBox CreateBox(bool? state) => new()
    {
        Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsThreeState = state == null, IsChecked = state
    };

    private static void Place(Grid grid, UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private void UpdateWitness()
    {
        changes++;
        WriteWitness();
    }

    private void WriteWitness() => witness.Text = $"{target.IsChecked}|{neighbor.IsChecked}|{fee.IsChecked}|{changes}";
}
