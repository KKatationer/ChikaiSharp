using System.Windows;
using ChikaiSharp.Views;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp;

public partial class App : Application
{
    internal bool OpenMainWindowOnStartup { get; init; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!OpenMainWindowOnStartup)
            return;

        try
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            Prompt.Show(null, ex.Message, "启动 ChikaiSharp", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
