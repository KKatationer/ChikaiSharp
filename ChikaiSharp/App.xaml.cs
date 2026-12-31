using ChikaiSharp.Views;
using System.Windows;

namespace ChikaiSharp;

public partial class App : Application
{
    private Mutex? instanceMutex;

    internal bool OpenMainWindowOnStartup { get; init; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!OpenMainWindowOnStartup)
            return;

        try
        {
            instanceMutex = new Mutex(false, @"Local\ChikaiSharp.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                Shutdown();
                return;
            }

            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            Prompt.Show(null, ex.Message, "启动 ChikaiSharp", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            base.OnExit(e);
        }
        finally
        {
            instanceMutex?.Dispose();
        }
    }
}