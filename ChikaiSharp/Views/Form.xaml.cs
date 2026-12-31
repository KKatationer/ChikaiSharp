using ChikaiSharp.ViewModels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ChikaiSharp.Views;

internal sealed partial class Form : Window
{
    private readonly bool tiled;
    private readonly FormViewModel viewModel;
    private SettingsGrid? currentGrid;

    public Form(Window owner, string title, string action, bool tiled = false)
    {
        InitializeComponent();
        accept.Content = action;
        viewModel = new FormViewModel(() => DialogResult = true);
        DataContext = viewModel;
        this.tiled = tiled;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = title;
        Width = Math.Min(tiled ? 880 : 520, SystemParameters.WorkArea.Width);
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = tiled ? ResizeMode.CanResize : ResizeMode.NoResize;
        if (tiled)
        {
            MinWidth = Math.Min(360, Width);
            MinHeight = Math.Min(240, MaxHeight);
            // Let WPF finish centering the content-sized window before enabling manual sizing.
            ContentRendered += (_, _) =>
            {
                SizeToContent = SizeToContent.Manual;
                MaxHeight = double.PositiveInfinity;
            };
        }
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