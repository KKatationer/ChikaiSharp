using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ChikaiSharp.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel viewModel;

    private DiscoverySession? discovery;

    private Profile Profile => viewModel.Profile;

    private ConsoleEntry? Selected => viewModel.SelectedHost;

    public MainWindow()
    {
        viewModel = new MainWindowViewModel(new Profile(), Connect, () => Pair(Selected));
        DataContext = viewModel;
        InitializeComponent();
        WindowPlacement.TrackPlacement(this, Profile, "geometry");
        Loaded += HandleLoaded;
        PreviewKeyDown += HandleEscape;
        Closed += (_, _) =>
        {
            StopDiscovery();
            viewModel.Dispose();
        };
    }

    private void HandleLoaded(object sender, RoutedEventArgs e)
    {
        Guard(() =>
        {
            viewModel.Reload();
            viewModel.CoreReady = true;
            string discoverySetting = Profile.Setting("auto_discovery", "true");
            viewModel.DiscoveryEnabled = !discoverySetting.Equals("false", StringComparison.OrdinalIgnoreCase);
            viewModel.UpdatePsnAccount();
            Guard(StartDiscovery);
            _ = viewModel.RefreshRemoteHosts();

            Action startup = Profile.AutoConnectMac.Length == 0 ? PromptForPsnLogin : AutoConnect;
            Dispatcher.InvokeAsync(() => Guard(startup));
        }, "启动失败 · ");
    }

    private void HandleEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled || e.IsRepeat || !IsActive)
            return;

        if (Keyboard.Modifiers != ModifierKeys.None || Mouse.Captured is MenuBase)
            return;

        if (Prompt.Show(this, "退出 ChikaiSharp？", "退出", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            Close();

        e.Handled = true;
    }

    private void PromptForPsnLogin()
    {
        if (!IsVisible || !SessionOptions.Flag(Profile, "remote_play_ask", true))
            return;

        string[] keys = ["psn_auth_token", "psn_refresh_token", "psn_auth_token_expiry", "psn_account_id"];
        if (keys.All(key => Profile.Setting(key, "").Length != 0))
        {
            Profile.Set("remote_play_ask", "false");
            return;
        }

        var answer = Prompt.Show(this,
            "登录 PSN 以自动注册主机并从外网连接？\n\n选择“取消”可在下次启动时提醒。",
            "PSN 远程游玩", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.No)
            Profile.Set("remote_play_ask", "false");
        else if (answer == MessageBoxResult.Yes)
            _ = LoginAsync();
    }

    private void AutoConnect()
    {
        var entries = Profile.Consoles(viewModel.Discovered);
        var target = entries.FirstOrDefault(h => h.Registered && h.Mac == Profile.AutoConnectMac);
        if (target == null || !IsVisible)
            return;

        var waiting = CreateAutoConnectWindow(target, out var message);
        var host = WaitForAutomaticHost(waiting, message, target, entries);
        if (host != null)
            ShowStream(host, host.Remote);
    }

    private Window CreateAutoConnectWindow(ConsoleEntry target, out TextBlock message)
    {
        var waiting = new Window
        {
            Owner = this,
            Title = "自动连接",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        message = new TextBlock
        {
            Text = "正在查找 " + target.DisplayName + "…",
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(message);
        panel.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 16, 0, 0), });
        waiting.Content = panel;
        return waiting;
    }

    private ConsoleEntry? WaitForAutomaticHost(Window waiting, TextBlock message, ConsoleEntry target, IReadOnlyList<ConsoleEntry> entries)
    {
        using var lifetime = new CancellationTokenSource();
        var cancel = lifetime.Token;
        waiting.Closed += (_, _) => lifetime.Cancel();
        ConsoleEntry? host = null;
        FoundHost? directedResult = null;

        void OnDirected(List<FoundHost> items)
        {
            var found = items.Find(h => h.Mac == target.Mac && h.Ps5 == target.Ps5 && h.Power != HostPower.Unknown);
            Dispatcher.BeginInvoke(() =>
            {
                if (!cancel.IsCancellationRequested)
                    directedResult = found;
            });
        }

        async Task<List<RemoteConsole>> InteractiveDevices()
        {
            string token = await PsnLogin.ConnectionToken(waiting, Profile, cancel);
            cancel.ThrowIfCancellationRequested();
            if (token.Length == 0)
            {
                waiting.Close();
                cancel.ThrowIfCancellationRequested();
            }
            viewModel.UpdatePsnAccount();
            return await Psn.DevicesAsync(token, !target.Ps5, cancel);
        }

        waiting.Loaded += async (_, _) =>
        {
            try
            {
                host = await viewModel.FindAutomaticHostAsync(
                    target, entries, () => directedResult,
                    () => message.Text = $"正在通过 PSN 查找 {target.DisplayName}…",
                    InteractiveDevices, cancel);
                cancel.ThrowIfCancellationRequested();
                waiting.DialogResult = true;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested)
                    return;
                viewModel.Status = "自动连接失败 · " + ex.Message;
                waiting.Close();
            }
        };
        using var watcher = StartDirectedDiscovery(target.Address, OnDirected);
        return waiting.ShowDialog() == true ? host : null;
    }

    private ConsoleDiscovery? StartDirectedDiscovery(string address, Action<List<FoundHost>> onFound)
    {
        if (address.Length == 0 || discovery != null)
            return null;

        try
        {
            return new ConsoleDiscovery(address, onFound);
        }
        catch (SocketException ex)
        {
            Trace.WriteLine("定向发现失败 · " + ex.Message);
            return null;
        }
    }

    private void StartDiscovery()
    {
        if (discovery != null)
            return;

        var session = new DiscoverySession(
            action => Dispatcher.BeginInvoke(action),
            hosts =>
            {
                viewModel.Discovered = hosts;
                Guard(viewModel.Reload);
            });
        bool active = session.Start(Profile.Consoles([]), viewModel.DiscoveryEnabled);
        discovery = session;
        viewModel.Status = viewModel.DiscoveryEnabled
            ? "正在发现局域网内的 PS4 和 PS5。"
            : active
                ? "局域网自动发现已关闭，仍在刷新手动地址。"
                : "局域网自动发现已关闭。";
    }

    private void ReloadDiscoveryTargets()
    {
        StopDiscovery();
        viewModel.Reload();
        if (viewModel.CoreReady)
            StartDiscovery();
    }

    private void StopDiscovery()
    {
        discovery?.Dispose();
        discovery = null;
        viewModel.Discovered.Clear();
    }

    private void Guard(Action action, string errorPrefix = "")
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            viewModel.Status = errorPrefix + ex.Message;
        }
    }

    private void Discovery_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Profile.Set("auto_discovery", viewModel.DiscoveryEnabled ? "true" : "false");
        ReloadDiscoveryTargets();
    });

    private void HostMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (!viewModel.CanPair || sender is not ListViewItem { Content: ConsoleEntry host } row || !host.CanOpenHostMenu)
        {
            e.Handled = true;
            return;
        }
        row.IsSelected = true;
        row.ContextMenu.DataContext = host;
    }

    private void Wake_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (sender is not MenuItem { DataContext: ConsoleEntry { CanWake: true } host })
            return;

        ConsoleDevice.Wake(host.Address, Profile.Credential(host.Mac), host.Ps5);
        viewModel.Status = "已发送唤醒请求。";
    });

    private void EditAddress_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ConsoleEntry host })
            EditAddress(host);
    }

    private void EditAddress(ConsoleEntry target) => Guard(() =>
    {
        var form = new Form(this, "编辑地址", "保存");
        var address = form.Text("IP 地址或主机名", target.Address);
        if (!form.Accept(() =>
        {
            if (!Form.ValidAddress(address.Text))
                return "请输入有效的 IP 地址或主机名。";

            try
            {
                Profile.SaveManual(target, address.Text.Trim());
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
            {
                return ex.Message;
            }
        }))
            return;
        ReloadDiscoveryTargets();
    });

    private bool ConfirmRemoval(string title, string message) => Prompt.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Delete_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (sender is not MenuItem { DataContext: ConsoleEntry { IsManual: true } host })
            return;

        if (!ConfirmRemoval("删除手动地址", $"删除手动地址 {host.DisplayAddress}？此操作不会删除配对记录。"))
            return;

        Profile.RemoveManual(host.ManualIndex);
        ReloadDiscoveryTargets();
    });

    private void Forget_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (sender is not MenuItem { DataContext: ConsoleEntry { Registered: true } host })
            return;

        if (!ConfirmRemoval("删除配对记录", $"删除 {host.DisplayName} 的配对记录？再次串流需要重新配对。"))
            return;

        Profile.RemoveRegistration(host.Mac);
        ReloadDiscoveryTargets();
    });

    private void ClearPsn_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (!ConfirmRemoval("清除 PSN 凭据", "清除已保存的 PSN 登录信息和账号 ID？"))
            return;

        viewModel.ResetRemoteHosts();
        Profile.ClearPsn();
        viewModel.UpdatePsnAccount();
        viewModel.Reload();
        viewModel.Status = "已清除 PSN 凭据。";
    });

    private void EditPin_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (sender is not MenuItem { DataContext: ConsoleEntry { Registered: true } host })
            return;

        var form = new Form(this, "设置登录 PIN · " + host.DisplayName, "保存");
        var input = form.Pin("主机登录 PIN（4 位数字）");
        if (!form.Accept(() => input.Password.Length == 4 && input.Password.All(char.IsAsciiDigit) ? null : "请输入 4 位数字。"))
            return;

        Profile.SetConsolePin(host.Mac, input.Password);
        viewModel.Status = "登录 PIN 已保存，下次连接时使用。";
    });

    private void PairHost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ConsoleEntry { Registered: false } host })
            Pair(host);
    }

    private void Pair(ConsoleEntry? host) => Guard(() =>
    {
        var device = host == null ? null : host.Remote ?? Psn.RegistrationDevice(host, Profile.Consoles(viewModel.Discovered), viewModel.RemoteDevices);
        if (host != null && device != null)
            ChooseRegistration(host, device);
        else
            PairHost(host);
    });

    private void ChooseRegistration(ConsoleEntry host, RemoteConsole device)
    {
        var registration = new Form(this, "注册 " + device.Name, "继续");
        const string psnMethod = "通过 PSN 自动注册并连接";
        var method = registration.Choice("注册方式", [psnMethod, "使用主机上的配对码"], psnMethod);

        if (!registration.Accept())
            return;

        if (method.SelectedIndex == 1)
            PairHost(host);
        else
            ShowStream(host, device, true);
    }

    private void PairHost(ConsoleEntry? targetHost)
    {
        if (viewModel.IsPairing)
            return;

        var input = RegistrationDialog.Show(this, targetHost, Profile.Setting("psn_account_id", ""), SignInAsync);
        if (input == null)
            return;

        var (address, target, account, online, code, passcode) = input;
        viewModel.IsPairing = true;
        viewModel.Status = "正在等待主机完成配对…";

        try
        {
            var result = new RegistrationProgress(this).Run(address, target, account, online, code);
            if (result == null)
            {
                viewModel.Status = "配对未完成。";
                return;
            }

            Profile.StoreRegistration(address == "255.255.255.255" ? "" : address, result with { Pin = passcode });
            ReloadDiscoveryTargets();
            viewModel.Status = "配对完成。";
        }
        catch (Exception ex)
        {
            viewModel.Status = "配对失败 · " + ex.Message;
        }
        finally
        {
            viewModel.IsPairing = false;
        }
    }

    private void Host_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left &&
            ItemsControl.ContainerFromElement(Hosts, e.OriginalSource as DependencyObject) is ListViewItem &&
            viewModel.ConnectCommand.CanExecute(null))
            viewModel.ConnectCommand.Execute(null);
    }

    private void Connect() => Guard(() =>
    {
        if (Selected is not { } host)
            return;

        if (host.Remote != null)
        {
            ShowStream(host, host.Remote);
            return;
        }

        string address = host.Address;
        if (address.Length == 0)
        {
            var form = new Form(this, "连接 " + host.Name, "连接");
            var input = form.Text("IP 地址或主机名");
            if (!form.Accept(() => Form.ValidAddress(input.Text) ? null : "请输入有效的主机地址。"))
                return;
            address = input.Text.Trim();
        }

        ShowStream(host with
        {
            Address = address
        });
    });

    private void ShowStream(ConsoleEntry host, RemoteConsole? remote = null, bool register = false)
    {
        var stream = new StreamWindow(Profile, host, remote, register) { Owner = this };
        bool pausedDiscovery = false;
        void PauseDiscovery()
        {
            if (discovery == null)
                return;
            StopDiscovery();
            pausedDiscovery = true;
        }
        stream.StreamConnected += PauseDiscovery;
        try
        {
            if (remote != null)
                PauseDiscovery();
            Hide();
            stream.ShowDialog();
        }
        finally
        {
            if (IsLoaded && !Dispatcher.HasShutdownStarted)
            {
                Show();
                Activate();
                if (pausedDiscovery || register)
                    Guard(ReloadDiscoveryTargets);
            }
        }
        if (stream.EndMessage != null)
            viewModel.Status = stream.EndMessage;
    }

    private void DualSense_Click(object sender, RoutedEventArgs e) => Guard(() => DualSenseSettingsDialog.Edit(this, Profile));

    private void Display_Click(object sender, RoutedEventArgs e) => Guard(() => DisplayOptions.Edit(this, Profile));

    private void SessionOptions_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        SessionOptionsDialog.Edit(this, Profile);
        viewModel.Reload();
    });

    private void About_Click(object sender, RoutedEventArgs e) => Prompt.Show(this, "ChikaiSharp · Windows WPF / .NET 10（基于 chiaki-ng 1.10.1）\n\nchiaki-ng 作者 Street Pea。源自 Florian Markl 的 Chiaki 2.1.1。", "关于 ChikaiSharp");

    private async void RefreshPsn_Click(object sender, RoutedEventArgs e) => await viewModel.RefreshPsn();

    private async void Login_Click(object sender, RoutedEventArgs e) => await LoginAsync();

    private async Task LoginAsync()
    {
        if (await SignInAsync(this) != null)
            viewModel.Status = "PSN 登录完成，账号 ID 已保存。";
    }

    private async Task<string?> SignInAsync(Window owner)
    {
        try
        {
            owner.IsEnabled = false;
            viewModel.ResetRemoteHosts();
            viewModel.Reload();
            bool signedIn = await PsnLogin.SignIn(owner, Profile);
            if (signedIn)
                viewModel.UpdatePsnAccount();
            _ = viewModel.RefreshRemoteHosts();
            return signedIn ? Profile.Setting("psn_account_id", "") : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or PsnAuthorizationExpiredException or JsonException or InvalidOperationException
            or IOException or UnauthorizedAccessException or FormatException or Win32Exception
            or KeyNotFoundException or ArgumentException or OverflowException)
        {
            if (owner != this && owner.IsVisible)
                Prompt.Show(owner, ex.Message, "PSN 登录失败");
            else
                viewModel.Status = "PSN 登录失败 · " + ex.Message;
            return null;
        }
        finally
        {
            owner.IsEnabled = true;
        }
    }

    private async void Psn_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.CoreReady)
            return;

        try
        {
            IsEnabled = false;
            // Let startup token renewal finish before an interactive login can replace the account.
            if (viewModel.RemoteQuery is { IsCompleted: false })
                await viewModel.RefreshRemoteHosts();

            string token = await PsnLogin.ConnectionToken(this, Profile);
            if (token.Length == 0)
                return;

            var choices = await QueryPsnChoicesAsync(token);
            IsEnabled = true;
            ChoosePsnHost(choices);
        }
        catch (Exception ex)
        {
            if (ex is PsnAuthorizationExpiredException)
                viewModel.UpdatePsnAccount(expired: true);
            viewModel.Status = "PSN 连接失败 · " + ex.Message;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async Task<List<(RemoteConsole Device, ConsoleEntry? Host)>> QueryPsnChoicesAsync(string token)
    {
        viewModel.UpdatePsnAccount();
        var paired = Profile.Consoles([]).Where(h => h.Registered).DistinctBy(h => h.Mac).ToList();
        viewModel.Status = "正在查询 PSN 主机…";
        var devices = await Psn.DevicesAsync(token, includePs4: true);
        viewModel.RemoteDevices = devices.Where(d => d.Ps5).ToList();
        viewModel.Reload();

        // PSN identifies PS5s by name here, but provides a single primary PS4 route.
        return (
            from device in devices
            from host in paired
                .Where(h => h.Ps5 == device.Ps5 && (!h.Ps5 || h.Name == device.Name))
                .DefaultIfEmpty()
            select (device, host)
        ).ToList();
    }

    private void ChoosePsnHost(IReadOnlyList<(RemoteConsole Device, ConsoleEntry? Host)> choices)
    {
        var form = new Form(this, "PSN 远程连接", "继续");
        var names = choices.Select(c => c.Host == null
            ? $"{c.Device.Name} · 未注册"
            : $"{c.Host.Name} · {c.Host.Model}").ToArray();
        var choice = form.Choice("PSN 主机", names, names[0]);
        if (!form.Accept())
            return;

        var (device, host) = choices[choice.SelectedIndex];
        if (host != null)
            ShowStream(host, device);
        else if (device.Ps5)
            ChooseRegistration(new ConsoleEntry(device.Name, "", "", "", device.Ps5, false), device);
        else
            Prompt.Show(this, "PS4 未注册，请先在局域网内注册主机。", "PSN 远程连接", MessageBoxButton.OK, MessageBoxImage.Warning);

        viewModel.Reload();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Guard(() => VideoSettingsDialog.Edit(this, Profile));

    private void OpenProfileFolder_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Directory.CreateDirectory(Profile.Folder);
        Process.Start(new ProcessStartInfo(Profile.Folder) { UseShellExecute = true, });
    });
}