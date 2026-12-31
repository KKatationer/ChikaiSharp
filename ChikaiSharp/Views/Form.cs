using ChikaiSharp.ViewModels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace ChikaiSharp.Views;

internal sealed class Form : Window
{
    private readonly bool tiled;

    private readonly StackPanel fields = new();

    private readonly TextBlock error = new()
    {
        Foreground = System.Windows.Media.Brushes.Firebrick,
        TextWrapping = TextWrapping.Wrap,
    };

    private readonly FormViewModel viewModel;

    private SettingsGrid? currentGrid;

    public Form(Window owner, string title, string action, bool tiled = false)
    {
        viewModel = new FormViewModel(() => DialogResult = true);
        DataContext = viewModel;
        this.tiled = tiled;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = title;
        SetResourceReference(StyleProperty, typeof(Window));
        Width = Math.Min(tiled ? 880 : 520, SystemParameters.WorkArea.Width);
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = tiled ? ResizeMode.CanResize : ResizeMode.NoResize;
        if (tiled)
        {
            MinWidth = Math.Min(360, Width);
            MinHeight = Math.Min(240, MaxHeight);
            // Only constrain the initial height; maximized windows include an off-screen resize border.
            Loaded += (_, _) =>
            {
                SizeToContent = SizeToContent.Manual;
                MaxHeight = double.PositiveInfinity;
            };
        }
        var panel = new DockPanel();
        var footer = new StackPanel { Margin = new Thickness(20, 10, 20, 14) };
        error.SetBinding(TextBlock.TextProperty, nameof(FormViewModel.Error));
        footer.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 3, 0, 0),
        };
        var accept = new Button
        {
            Content = action,
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0),
        };
        accept.SetResourceReference(StyleProperty, "PrimaryButton");
        accept.SetBinding(Button.CommandProperty, nameof(FormViewModel.AcceptCommand));
        buttons.Children.Add(accept);
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0) };
        cancel.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = accept });
        buttons.Children.Add(cancel);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);

        fields.Margin = new Thickness(22, 10, 22, 18);
        panel.Children.Add(new ScrollViewer
        {
            Content = fields,
            Background = System.Windows.Media.Brushes.White,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        Content = panel;
    }

    private T Field<T>(string label, T input, bool fullWidth = false) where T : Control
    {
        input.MinHeight = 34;
        var caption = new Label
        {
            Content = label,
            Target = input,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 10, 0, 4),
            FontWeight = FontWeights.SemiBold,
        };
        caption.SetResourceReference(ContentControl.ContentTemplateProperty, "SettingCaption");
        AutomationProperties.SetLabeledBy(input, caption);
        var field = new StackPanel();
        field.Children.Add(caption);
        field.Children.Add(input);
        Place(field, fullWidth);
        return input;
    }

    public void Section(string title)
    {
        var heading = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, fields.Children.Count == 0 ? 2 : 18, 0, 0),
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var rule = new Border
        {
            Child = heading,
            Padding = new Thickness(0, 0, 0, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        rule.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        fields.Children.Add(rule);
        currentGrid = null;
    }

    public void Add(UIElement field)
    {
        if (field is Button button && button.ReadLocalValue(MarginProperty) == DependencyProperty.UnsetValue)
            button.Margin = new Thickness(0, 8, 0, 0);

        if (field is CheckBox box && box.Content is string)
        {
            box.SetResourceReference(ContentControl.ContentTemplateProperty, "SettingCaption");
            box.VerticalContentAlignment = VerticalAlignment.Center;
            box.MinHeight = 28;
        }

        Place(field);
    }

    private void Place(UIElement field, bool fullWidth = false)
    {
        if (!tiled || fullWidth)
        {
            fields.Children.Add(field);
            currentGrid = null;
            return;
        }

        if (currentGrid == null)
        {
            currentGrid = new SettingsGrid();
            fields.Children.Add(currentGrid);
        }

        currentGrid.Children.Add(field);
    }

    public TextBox Text(string label, string value = "", bool fullWidth = false)
    {
        var input = new TextBox { Text = value };
        input.SetResourceReference(StyleProperty, "FormInput");
        return Field(label, input, fullWidth);
    }

    internal static bool ValidAddress(string address) =>
        Uri.CheckHostName(address.Trim()) != UriHostNameType.Unknown;

    public PasswordBox Pin(string label)
    {
        var input = Field(label, new PasswordBox { MaxLength = 4 });
        input.SetResourceReference(StyleProperty, "FormInput");
        viewModel.CanAccept = false;
        input.PasswordChanged += (_, _) => viewModel.CanAccept = input.Password.Length == 4 && input.Password.All(char.IsAsciiDigit);
        Loaded += (_, _) => input.Focus();
        return input;
    }

    public ComboBox Choice<T>(string label, IEnumerable<T> values, T selected, bool fullWidth = false)
    {
        var box = Field(label, new ComboBox { ItemsSource = values.ToArray(), SelectedItem = selected }, fullWidth);
        if (box.SelectedIndex < 0)
            box.SelectedIndex = 0;
        return box;
    }

    public bool Accept(Func<string?>? validation = null)
    {
        viewModel.Validate = validation;
        return ShowDialog() == true;
    }
}