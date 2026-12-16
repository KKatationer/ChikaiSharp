using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using ChikaiSharp.Services;

namespace ChikaiSharp.Views.Dialogs;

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
    private bool complete,
        cancelRequested;
    private nint handle;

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
            if (handle == 0 || complete)
                return;
            e.Cancel = true;
            if (cancelRequested)
                return;
            cancelRequested = true;
            action.IsEnabled = false;
            state.Text = "正在取消配对…";
            Native.wpf_register_stop(handle);
        };
    }

    internal Native.Registration? Run(
        string address,
        int target,
        byte[] account,
        string? online,
        uint pin,
        uint consolePin,
        bool broadcast
    )
    {
        Native.Registration? result = null;
        SessionLog.LogCallback message = (level, ptr, _) =>
        {
            string line = Marshal.PtrToStringUTF8(ptr) ?? "";
            Dispatcher.BeginInvoke(() =>
            {
                log.AppendText(line + Environment.NewLine);
                log.ScrollToEnd();
            });
        };
        Native.RegistrationFinished finished = (status, ptr) =>
        {
            Native.Registration? host =
                ptr == 0 ? null : Marshal.PtrToStructure<Native.Registration>(ptr);
            Dispatcher.BeginInvoke(() =>
            {
                complete = true;
                if (cancelRequested || status == 0)
                {
                    Close();
                    return;
                }
                if (host.HasValue)
                {
                    result = host;
                    Close();
                    return;
                }
                state.Text =
                    "配对失败。请核对主机地址，并在 PS5 的“关联设备”页面获取有效配对码后重试。";
                action.Content = "关闭";
            });
        };
        Native.Check(
            Native.wpf_register_start(
                address,
                target,
                account,
                online,
                pin,
                consolePin,
                broadcast ? 1 : 0,
                message,
                finished,
                out handle
            )
        );
        try
        {
            ShowDialog();
        }
        finally
        {
            if (!complete)
                Native.wpf_register_stop(handle);
            Native.wpf_register_close(handle);
            handle = 0;
            GC.KeepAlive(message);
            GC.KeepAlive(finished);
        }
        return result;
    }
}
