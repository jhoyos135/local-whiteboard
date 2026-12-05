using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace LocalWhiteboard;

internal sealed class FormWindow : Window
{
    private readonly StackPanel fields = new() { Margin = new Thickness(20, 14, 20, 10) };
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly Button submit = new() { IsDefault = true, MinWidth = 90 };
    private Control? initial;

    public FormWindow(Window parent, string title, double width = 480, bool allowResize = false)
    {
        Owner = parent;
        Title = title;
        ShowInTaskbar = false;
        var workArea = StartupWindowBounds.GetWorkAreaSize(parent) ?? SystemParameters.WorkArea.Size;
        Width = Math.Min(width, workArea.Width);
        MaxWidth = workArea.Width;
        MaxHeight = Math.Min(workArea.Height, Math.Max(380, workArea.Height - 60));
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = allowResize ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize;
        FontFamily = parent.FontFamily;
        FontSize = parent.FontSize;
        SetResourceReference(ForegroundProperty, "Ink");
        SetResourceReference(BackgroundProperty, "Shell");
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorInk");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        KeyboardNavigation.SetTabNavigation(layout, KeyboardNavigationMode.Cycle);
        layout.Children.Add(new ScrollViewer
        {
            Content = fields,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        var footer = new StackPanel { Margin = new Thickness(20, 2, 20, 14) };
        footer.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 });
        buttons.Children.Add(submit);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);
        Content = layout;
        Loaded += (_, _) =>
        {
            StartupWindowBounds.Fit(this);
            if (initial is TextBox text && !text.AcceptsReturn)
                text.SelectAll();
            Keyboard.Focus(initial ?? submit);
        };
    }

    public TextBox AddText(string label, string value, bool multiline = false, int maximumLength = 2000)
    {
        var text = new TextBox
        {
            Text = value, MaxLength = maximumLength, AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            MinHeight = multiline ? 110 : 36, MaxHeight = multiline ? 180 : double.PositiveInfinity,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden
        };
        AddField(label, text);
        return text;
    }

    public ComboBox AddChoice<T>(string label, IReadOnlyList<T> items, int initialIndex)
    {
        var choice = new ComboBox { ItemsSource = items, SelectedIndex = initialIndex, MinHeight = 36 };
        AddField(label, choice);
        return choice;
    }

    public void AddNote(string note)
    {
        fields.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
    }

    public void AddVisual(UIElement element) => fields.Children.Add(element);

    public Button AddAction(string title, Action action)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        button.Click += (_, _) => action();
        fields.Children.Add(button);
        initial ??= button;
        return button;
    }

    public bool Run(string accept, Func<string?>? validate = null)
    {
        submit.Content = accept;
        submit.Click += (_, _) =>
        {
            var message = validate?.Invoke();
            if (string.IsNullOrEmpty(message))
                DialogResult = true;
            else
            {
                SetValidationMessage(message);
                Keyboard.Focus(initial ?? submit);
            }
        };
        return ShowDialog() == true;
    }

    private void AddField(string name, Control control)
    {
        var label = new Label { Content = name, Target = control, Padding = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(control, name);
        AutomationProperties.SetLabeledBy(control, label);
        fields.Children.Add(label);
        control.Margin = new Thickness(0, 0, 0, 10);
        fields.Children.Add(control);
        initial ??= control;
    }

    private void SetValidationMessage(string message)
    {
        error.Text = message;
        AutomationProperties.SetName(error, message);
        var peer = UIElementAutomationPeer.FromElement(error) ?? UIElementAutomationPeer.CreatePeerForElement(error);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
