using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ChikaiSharp.Views.Dialogs;

internal static class Prompt
{
    internal static MessageBoxResult Show(
        Window? owner,
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None
    )
    {
        MessageBoxResult[] choices = buttons switch
        {
            MessageBoxButton.OK => [MessageBoxResult.OK],
            MessageBoxButton.OKCancel => [MessageBoxResult.OK, MessageBoxResult.Cancel],
            MessageBoxButton.YesNo => [MessageBoxResult.Yes, MessageBoxResult.No],
            MessageBoxButton.YesNoCancel =>
                [MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel],
            _ => throw new ArgumentOutOfRangeException(nameof(buttons)),
        };
        if (defaultResult == MessageBoxResult.None)
            defaultResult = choices[0];

        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            ShowInTaskbar = owner == null,
            WindowStartupLocation = owner == null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
            Width = Math.Min(460, SystemParameters.WorkArea.Width),
            MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
        };
        dialog.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));

        var layout = new DockPanel();
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 12, 20, 12),
        };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);

        var body = new Border
        {
            Background = Brushes.White,
            BorderThickness = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(20),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        body.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        if (image == MessageBoxImage.Error)
            body.BorderBrush = Brushes.Firebrick;
        layout.Children.Add(body);
        dialog.Content = layout;

        var result = MessageBoxResult.None;
        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = choice switch
                {
                    MessageBoxResult.Yes => "是(_Y)",
                    MessageBoxResult.No => "否(_N)",
                    MessageBoxResult.Cancel => "取消",
                    _ => "确定",
                },
                IsDefault = choice == defaultResult,
                IsCancel = choice == MessageBoxResult.Cancel || buttons == MessageBoxButton.OK,
                MinWidth = 76,
                Margin = new Thickness(8, 0, 0, 0),
            };
            if (button.IsDefault)
            {
                button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
                dialog.ContentRendered += (_, _) => button.Focus();
            }
            button.Click += (_, _) =>
            {
                result = choice;
                dialog.DialogResult = true;
            };
            actions.Children.Add(button);
        }
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && e.IsRepeat)
                e.Handled = true;
        };
        dialog.Closing += (_, e) =>
        {
            if (result != MessageBoxResult.None)
                return;
            if (buttons == MessageBoxButton.YesNo)
                e.Cancel = true;
            else
                result = buttons == MessageBoxButton.OK ? MessageBoxResult.OK : MessageBoxResult.Cancel;
        };
        dialog.CommandBindings.Add(
            new CommandBinding(
                ApplicationCommands.Copy,
                (_, _) =>
                {
                    try
                    {
                        Clipboard.SetText(title + Environment.NewLine + Environment.NewLine + message);
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        // Another process may temporarily own the clipboard.
                    }
                }
            )
        );
        dialog.ShowDialog();
        return result;
    }
}
