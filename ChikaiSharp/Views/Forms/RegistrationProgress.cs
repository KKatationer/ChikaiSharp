using ChikaiSharp.Models;
using ChikaiSharp.Services;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;

namespace ChikaiSharp.Views;

internal sealed class RegistrationProgress : Window
{
    private readonly TextBox log = new()
    {
        IsReadOnly = true,
        Height = 160,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private readonly TextBlock state = new()
    {
        Text = "正在查找主机…",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 8),
    };

    private readonly Button action = new()
    {
        Content = "取消",
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(0, 8, 0, 0),
    };

    private bool complete;
    private bool cancelRequested;
    private CancellationTokenSource? managed;

    internal RegistrationProgress(Window owner)
    {
        Owner = owner;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "配对进度";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 470;
        SizeToContent = SizeToContent.Height;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(state);
        panel.Children.Add(log);
        panel.Children.Add(action);
        Content = panel;
        action.Click += (_, _) => Close();
        Closing += (_, e) =>
        {
            if (managed == null || complete)
                return;
            e.Cancel = true;
            if (cancelRequested)
                return;
            cancelRequested = true;
            action.IsEnabled = false;
            state.Text = "正在取消配对…";
            managed.Cancel();
        };
    }

    internal PairedHost? Run(string address, int target, byte[] account, string? online, uint pin)
    {
        using var cancellation = new CancellationTokenSource();
        managed = cancellation;
        PairedHost? result = null;
        ContentRendered += async (_, _) =>
        {
            log.AppendText("正在使用局域网配对…");

            try
            {
                var host = await ConsoleRegistration.RegisterAsync(
                    address,
                    target,
                    account,
                    online,
                    pin,
                    cancellation.Token);
                if (!cancelRequested)
                    result = host;
            }
            catch (OperationCanceledException)
            {
                if (!cancelRequested)
                    state.Text = "配对超时，请检查主机地址和网络连接。";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or CryptographicException or ArgumentException)
            {
                state.Text = "配对失败：" + ex.Message;
            }
            complete = true;

            if (cancelRequested || result != null)
                Close();
            else
                action.Content = "关闭";
        };
        ShowDialog();
        return result;
    }
}