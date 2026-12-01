using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace WpfAutomationFixture;

internal sealed class WindowScopeFixture : Window
{
    public WindowScopeFixture(bool foreign)
    {
        Title = foreign ? "UIA scope fixture foreign" : "UIA scope fixture main";
        AutomationProperties.SetAutomationId(this, foreign ? "Scope.Foreign" : "Scope.Main");
        Width = 510;
        Height = 470;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new StackPanel { Margin = new Thickness(16) };
        Content = root;
        AddControls(root, "Main");
        if (foreign) return;

        root.Children.Add(ActionButton("Open separate modeless window", "Scope.OpenSecond", () =>
        {
            var secondContent = new StackPanel { Margin = new Thickness(16) };
            var second = Id(new Window
            {
                Title = "UIA scope fixture second", Width = 390, Height = 275,
                Content = secondContent, WindowStartupLocation = WindowStartupLocation.CenterScreen
            }, "Scope.Second");
            AddControls(secondContent, "Second");
            secondContent.Children.Add(ActionButton("Close second window", "Scope.CloseSecond", second.Close));
            second.Show();
        }));

        root.Children.Add(ActionButton("Open blocking dialog", "Scope.OpenModal", () =>
        {
            var content = new StackPanel { Margin = new Thickness(16) };
            var dialog = Id(new Window
            {
                Title = "UIA scope fixture modal", Width = 410, Height = 205, Owner = this,
                Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner
            }, "Scope.Modal");
            content.Children.Add(ActionButton("Close scope dialog", "Scope.CloseModal", dialog.Close));
            dialog.ShowDialog();
        }));
        AddDecorations(root);
        root.Children.Add(ActionButton("Open two documents", "Scope.OpenDocuments", () =>
        {
            Height = 670;
            root.Children.Add(Document("Source project"));
            root.Children.Add(Document("Test project"));
        }));
    }

    private static GroupBox Document(string name)
    {
        var counter = Id(new TextBox { Text = name + ":initial" }, "Scope.DocumentCounter");
        var body = new StackPanel();
        body.Children.Add(counter);
        body.Children.Add(ActionButton("New unit", "Scope.NewUnit", () => counter.Text = name + ":created"));
        return Id(new GroupBox { Header = name, Content = body }, "Scope.Document");
    }

    private void AddDecorations(Panel panel)
    {
        var shadowHandle = Id(new TextBox { IsReadOnly = true }, "Scope.ShadowHandle");
        var tooltipHandle = Id(new TextBox { IsReadOnly = true }, "Scope.ToolTipHandle");
        Window? shadow = null;
        var tooltip = new ToolTip
        {
            Content = "Test-owned decoration only", Placement = PlacementMode.Bottom, StaysOpen = true
        };
        var show = ActionButton("Open test window decorations", "Scope.OpenDecorations", () =>
        {
            if (shadow != null) return;
            shadow = Id(new Window
            {
                Title = "Scope Fixture Shadow", Owner = this, Width = 245, Height = 72,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                Content = new TextBlock { Text = "Test-owned shadow window" }
            }, "Scope.Shadow");
            AutomationProperties.SetName(shadow, "ActiproWindowChromeShadow");
            shadow.Show();
            shadowHandle.Text = new WindowInteropHelper(shadow).Handle.ToInt64().ToString();
            tooltip.IsOpen = true;
        });
        tooltip.PlacementTarget = show;
        tooltip.Opened += (_, _) => tooltipHandle.Text = ((HwndSource)PresentationSource.FromVisual(tooltip)).Handle.ToInt64().ToString();
        panel.Children.Add(show);
        panel.Children.Add(shadowHandle);
        panel.Children.Add(tooltipHandle);
        panel.Children.Add(ActionButton("Close test window decorations", "Scope.CloseDecorations", () =>
        {
            tooltip.IsOpen = false;
            shadow?.Close();
            shadow = null;
        }));
    }

    private static void AddControls(Panel panel, string scope)
    {
        var counter = Id(new TextBox { Text = scope + ":0", IsReadOnly = true }, "Scope.Counter");
        var mutations = 0;
        panel.Children.Add(counter);
        panel.Children.Add(Id(new TextBox { Text = scope + ":initial" }, "Scope.Editor"));
        panel.Children.Add(ActionButton("Commit in " + scope, "Scope.Commit",
            () => counter.Text = scope + ":" + ++mutations));

        var expanded = Id(new TextBox { Text = "0", IsReadOnly = true }, "Scope.ExpansionCount");
        var invoked = Id(new TextBox { Text = "0", IsReadOnly = true }, "Scope.DefaultInvokeCount");
        var handle = Id(new TextBox { IsReadOnly = true }, "Scope.PopupHandle");
        var opens = 0;
        var invokes = 0;
        var popupChoice = ActionButton("Choose " + scope + " popup item", "Scope.PopupChoice",
            () => counter.Text = scope + ":" + ++mutations);
        var dropDown = Id(new ScopeDropDown(popupChoice) { Content = "Expand " + scope }, "Scope.DropDown");
        dropDown.PopupOpened += (_, _) =>
        {
            expanded.Text = (++opens).ToString();
            handle.Text = dropDown.PopupHandle.ToInt64().ToString();
        };
        dropDown.PopupClosed += (_, _) => handle.Clear();
        dropDown.Click += (_, _) => invoked.Text = (++invokes).ToString();
        panel.Children.Add(dropDown);
        panel.Children.Add(expanded);
        panel.Children.Add(invoked);
        panel.Children.Add(handle);
    }

    private static Button ActionButton(string label, string id, Action action)
    {
        var button = Id(new Button { Content = label, Height = 28 }, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static T Id<T>(T element, string id) where T : DependencyObject
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    private sealed class ScopeDropDown : Button
    {
        private readonly Border popupContent;
        private HwndSource? popup;

        public ScopeDropDown(Button choice)
        {
            popupContent = new Border { Child = choice, Padding = new Thickness(6), Background = SystemColors.WindowBrush };
            Unloaded += (_, _) => ClosePopup();
        }

        public IntPtr PopupHandle => popup?.Handle ?? IntPtr.Zero;
        public event EventHandler? PopupOpened;
        public event EventHandler? PopupClosed;

        protected override AutomationPeer OnCreateAutomationPeer() => new ScopeDropDownPeer(this);

        private void OpenPopup()
        {
            if (popup != null) return;
            var owner = new WindowInteropHelper(Window.GetWindow(this)).Handle;
            var position = PointToScreen(new Point(0, ActualHeight));
            // The popup uses an independently rooted WPF provider on its owned HWND.
            popup = new HwndSource(new HwndSourceParameters("Scope Fixture Popup")
            {
                ParentWindow = owner, PositionX = (int)position.X, PositionY = (int)position.Y,
                Width = 235, Height = 60,
                WindowStyle = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
                ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
            popup.RootVisual = popupContent;
            PopupOpened?.Invoke(this, EventArgs.Empty);
        }

        private void ClosePopup()
        {
            if (popup == null) return;
            popup.RootVisual = null;
            popup.Dispose();
            popup = null;
            PopupClosed?.Invoke(this, EventArgs.Empty);
        }

        private sealed class ScopeDropDownPeer(ScopeDropDown control) : ButtonAutomationPeer(control), IExpandCollapseProvider
        {
            public override object? GetPattern(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPattern(patternInterface);

            public ExpandCollapseState ExpandCollapseState =>
                control.popup == null ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded;

            public void Expand() => control.OpenPopup();
            public void Collapse() => control.ClosePopup();
        }
    }
}
