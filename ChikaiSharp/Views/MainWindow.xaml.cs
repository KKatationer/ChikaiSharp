using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;
using ChikaiSharp.Views.Dialogs;
using ChikaiSharp.Views.Settings;

namespace ChikaiSharp.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel viewModel;
    private DiscoverySession? discovery;

    private Profile profile => viewModel.Profile;
    private ConsoleEntry? Selected => viewModel.SelectedHost;

    public MainWindow()
    {
        viewModel = new MainWindowViewModel(new Profile(), Connect, () => Pair(Selected));
        DataContext = viewModel;
        InitializeComponent();
        StreamGeometry.Attach(this, profile, "geometry");
        Loaded += (_, _) =>
        {
            try
            {
                viewModel.Reload();
                viewModel.CoreReady = true;
                viewModel.DiscoveryEnabled = !profile
                    .Setting("auto_discovery", "true")
                    .Equals("false", StringComparison.OrdinalIgnoreCase);
                viewModel.UpdatePsnAccount();
                Guard(StartDiscovery);
                _ = viewModel.RefreshRemoteHosts();
                if (profile.AutoConnectMac.Length != 0)
                    Dispatcher.InvokeAsync(() => Guard(AutoConnect));
                else
                    Dispatcher.InvokeAsync(() => Guard(FirstRun));
            }
            catch (Exception ex)
            {
                viewModel.Status = "启动失败 · " + ex.Message;
            }
        };
        PreviewKeyDown += HomeKey;
        Closed += (_, _) =>
        {
            StopDiscovery();
            viewModel.Dispose();
        };
    }

    private void HomeKey(object sender, KeyEventArgs e)
    {
        if (
            e.Handled
            || e.IsRepeat
            || Keyboard.Modifiers != ModifierKeys.None
            || !IsActive
            || System.Windows.Input.Mouse.Captured is System.Windows.Controls.Primitives.MenuBase
        )
            return;
        if (e.Key != Key.Escape)
            return;
        if (
            Prompt.Show(this, "退出 ChikaiSharp？", "退出", MessageBoxButton.YesNo)
            == MessageBoxResult.Yes
        )
            Close();
        e.Handled = true;
    }

    private void FirstRun()
    {
        if (!IsVisible)
            return;
        if (
            new[]
            {
                "psn_auth_token",
                "psn_refresh_token",
                "psn_auth_token_expiry",
                "psn_account_id",
            }.All(key => profile.Setting(key, "").Length != 0)
        )
        {
            if (SessionOptions.Flag(profile, "remote_play_ask", true))
                profile.Set("remote_play_ask", "false");
        }
        else if (SessionOptions.Flag(profile, "remote_play_ask", true))
        {
            var answer = Prompt.Show(this, "登录 PSN 以自动注册主机并从外网连接？\n\n选择“取消”可在下次启动时提醒。", "PSN 远程游玩", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.No)
                profile.Set("remote_play_ask", "false");
            else if (answer == MessageBoxResult.Yes)
                Login_Click(this, new RoutedEventArgs());
        }
    }

    private void AutoConnect()
    {
        var entries = profile.Consoles(viewModel.Discovered);
        var target = entries.FirstOrDefault(h => h.Registered && h.Mac == profile.AutoConnectMac);
        if (target == null || !IsVisible)
            return;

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
        var message = new TextBlock
        {
            Text = "正在查找 " + target.DisplayName + "…",
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(message);
        panel.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 16, 0, 0), });
        waiting.Content = panel;
        using var lifetime = new CancellationTokenSource();
        var cancel = lifetime.Token;
        waiting.Closed += (_, _) => lifetime.Cancel();
        ConsoleEntry? host = null;
        RemoteConsole? remote = null;
        FoundHost? directedResult = null;
        ConsoleDiscovery? watcher = null;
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
            string token = await PsnLogin.ConnectionToken(waiting, profile, false, cancel);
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
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ConsoleEntry? Local()
                {
                    var found = viewModel.Discovered.FirstOrDefault(h => h.Mac == target.Mac && h.Ps5 == target.Ps5 && h.Power != HostPower.Unknown) ?? directedResult;
                    return found == null
                        ? null
                        : target with
                        {
                            Address = found.Address,
                            Power = found.Power,
                        };
                }
                while ((host = Local()) == null && clock.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(150, cancel);
                if (host == null && !target.Ps5 && target.Address.Length > 0)
                    host = target;
                if (host == null)
                {
                    message.Text = "正在通过 PSN 查找 " + target.DisplayName + "…";
                    var devices = new List<RemoteConsole>();
                    try
                    {
                        var lookup = viewModel.QueryRemoteHosts();
                        while (!lookup.IsCompleted && (host = Local()) == null)
                        {
                            cancel.ThrowIfCancellationRequested();
                            await Task.WhenAny(lookup, Task.Delay(150, cancel));
                        }
                        if (host == null)
                            devices = await lookup;
                        if (
                            host == null
                            && target.Address.Length == 0
                            && !viewModel.HasPsnCredentials()
                        )
                            devices = await InteractiveDevices();
                    }
                    catch (PsnAuthorizationExpiredException) when (target.Address.Length == 0)
                    {
                        devices = await InteractiveDevices();
                    }
                    catch (Exception)
                        when (target.Address.Length > 0 && !cancel.IsCancellationRequested)
                    {
                        // A manual address may still accept Remote Play when both discovery and PSN are unavailable.
                    }
                    if (!target.Ps5 && viewModel.HasPsnCredentials() && !devices.Any(d => !d.Ps5))
                        devices = [.. devices, Psn.PrimaryPs4()];
                    host = Local() ?? Psn.AutomaticRoute(target, devices, entries);
                    if (host == null)
                        throw new InvalidOperationException("PSN 未找到所选主机。");
                    remote = host.Remote;
                }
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
        bool accepted;
        try
        {
            if (target.Address.Length > 0 && discovery == null)
            {
                try
                {
                    watcher = new ConsoleDiscovery(target.Address, OnDirected);
                }
                catch (SocketException) { }
            }
            accepted = waiting.ShowDialog() == true;
        }
        finally
        {
            watcher?.Dispose();
        }
        if (accepted && host != null)
            ShowStream(host, remote);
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
        bool active = session.Start(profile.Consoles([]), viewModel.DiscoveryEnabled);
        discovery = session;
        viewModel.Status = viewModel.DiscoveryEnabled
            ? "正在发现局域网内的 PS4 和 PS5。"
            : active ? "局域网自动发现已关闭，仍在刷新手动地址。" : "局域网自动发现已关闭。";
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

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            viewModel.Status = ex.Message;
        }
    }

    private void Discovery_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            profile.Set("auto_discovery", viewModel.DiscoveryEnabled ? "true" : "false");
            ReloadDiscoveryTargets();
        });

    private static bool ValidAddress(string address) =>
        Uri.CheckHostName(address.Trim()) != UriHostNameType.Unknown;

    private void HostMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (!viewModel.CanPair || sender is not ListViewItem { Content: ConsoleEntry host } row || !host.CanOpenHostMenu)
        {
            e.Handled = true;
            return;
        }
        row.IsSelected = true;
        // Discovery can rebuild the list while the menu is open.
        row.ContextMenu.DataContext = host;
    }

    private void Wake_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (sender is not MenuItem { DataContext: ConsoleEntry { CanWake: true } host })
                return;
            ConsoleDevice.Wake(host.Address, profile.Credential(host.Mac), host.Ps5);
            viewModel.Status = "已发送唤醒请求。";
        });

    private void EditAddress_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ConsoleEntry host })
            EditAddress(host);
    }

    private void EditAddress(ConsoleEntry target) =>
        Guard(() =>
        {
            var form = new Form(this, "编辑地址", "保存");
            var address = form.Text("IP 地址或主机名", target.Address);
            if (!form.Accept(() =>
            {
                if (!ValidAddress(address.Text))
                    return "请输入有效的 IP 地址或主机名。";
                try
                {
                    profile.SaveManual(target, address.Text.Trim());
                    return null;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException
                    or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    return ex.Message;
                }
            }))
                return;
            ReloadDiscoveryTargets();
        });

    private void Delete_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (sender is not MenuItem { DataContext: ConsoleEntry { IsManual: true } host })
                return;
            if (Prompt.Show(this, $"删除手动地址 {host.DisplayAddress}？此操作不会删除配对记录。",
                "删除手动地址", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            profile.RemoveManual(host.ManualIndex);
            ReloadDiscoveryTargets();
        });

    private void Forget_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (sender is not MenuItem { DataContext: ConsoleEntry { Registered: true } host })
                return;
            if (
                Prompt.Show(this, $"删除 {host.DisplayName} 的配对记录？再次串流需要重新配对。", "删除配对记录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes
            )
                return;
            profile.RemoveRegistration(host.Mac);
            ReloadDiscoveryTargets();
        });

    private void ClearPsn_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (
                Prompt.Show(this, "清除已保存的 PSN 登录信息和账号 ID？", "清除 PSN 凭据", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes
            )
                return;
            viewModel.ResetRemoteHosts();
            profile.ClearPsn();
            viewModel.UpdatePsnAccount();
            viewModel.Reload();
            viewModel.Status = "已清除 PSN 凭据。";
        });

    private void EditPin_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (sender is not MenuItem { DataContext: ConsoleEntry { Registered: true } host })
                return;
            var form = new Form(this, "设置登录 PIN · " + host.DisplayName, "保存");
            var input = form.Pin("主机登录 PIN（4 位数字）");
            if (
                !form.Accept(() => input.Password.Length == 4 && input.Password.All(char.IsAsciiDigit) ? null : "请输入 4 位数字。")
            )
                return;
            profile.SetConsolePin(host.Mac, input.Password);
            viewModel.Status = "登录 PIN 已保存，下次连接时使用。";
        });

    private void PairHost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ConsoleEntry { Registered: false } host })
            Pair(host);
    }

    private void Pair(ConsoleEntry? host) =>
        Guard(() =>
        {
            var device =
                host == null
                    ? null
                    : host.Remote ?? Psn.RegistrationDevice(host, profile.Consoles(viewModel.Discovered), viewModel.RemoteDevices);
            if (host != null && device != null)
                ChooseRegistration(host, device);
            else
                PairHost(host);
        });

    private void ChooseRegistration(ConsoleEntry host, RemoteConsole device)
    {
        var registration = new Form(this, "注册 " + device.Name, "继续");
        const string psnMethod = "通过 PSN 自动注册并连接";
        var method = registration.Choice("注册方式", new[] { psnMethod, "使用主机上的配对码" }, psnMethod);
        if (!registration.Accept())
            return;
        if (method.SelectedIndex == 1)
            PairHost(host);
        else
        {
            ShowStream(host, device, true);
            ReloadDiscoveryTargets();
        }
    }

    private void PairHost(ConsoleEntry? targetHost)
    {
        if (viewModel.IsPairing)
            return;
        var form = new Form(this, "注册主机", "配对");
        var addr = form.Text("主机地址", targetHost?.Address ?? "");
        string[] models = ["PS5", "PS4 · 8.0 及以上", "PS4 · 7.x", "PS4 · 7.0 以下"];
        var model = form.Choice("主机系统", models, targetHost?.Ps5 == false ? models[1] : models[0]);
        var id = form.Text("PSN Account ID（Base64）／旧版 PS4 的 Online ID", profile.Setting("psn_account_id", ""));
        var lookup = new Button
        {
            Content = "按 PSN 在线 ID 公开查询",
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var signIn = new Button
        {
            Content = "登录 PSN 并填入 Account ID",
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        form.Add(signIn);
        signIn.Click += async (_, _) =>
        {
            form.IsEnabled = false;
            try
            {
                viewModel.ResetRemoteHosts();
                viewModel.Reload();
                if (await PsnLogin.SignIn(form, profile))
                {
                    viewModel.UpdatePsnAccount();
                    id.Text = profile.Setting("psn_account_id", "");
                }
                _ = viewModel.RefreshRemoteHosts();
            }
            catch (Exception ex)
            {
                if (form.IsVisible)
                    Prompt.Show(form, ex.Message, "PSN 登录失败");
            }
            finally
            {
                form.IsEnabled = true;
            }
        };
        form.Add(lookup);
        lookup.Click += async (_, _) =>
        {
            var query = new Form(form, "公开查询 Account ID", "查询");
            var onlineId = query.Text("PSN 在线 ID（查询服务为 psn.flipscreen.games）");
            if (
                !query.Accept(() => string.IsNullOrWhiteSpace(onlineId.Text) ? "请输入在线 ID。" : null)
            )
                return;
            lookup.IsEnabled = false;
            try
            {
                id.Text = await PsnLogin.PublicAccount(onlineId.Text.Trim());
            }
            catch (Exception ex)
            {
                if (form.IsVisible)
                    Prompt.Show(form, ex.Message, "查询失败");
            }
            finally
            {
                lookup.IsEnabled = true;
            }
        };
        var pin = form.Text("主机显示的 8 位配对码");
        var login = form.Text("主机登录 PIN（选填，4 位）");
        byte[] account = new byte[8];
        if (
            !form.Accept(() =>
            {
                if (!ValidAddress(addr.Text))
                    return "请输入有效的主机地址。";
                if (pin.Text.Length != 8 || !pin.Text.All(char.IsAsciiDigit))
                    return "配对码须为 8 位数字。";
                if (
                    login.Text.Length != 0
                    && (login.Text.Length != 4 || !login.Text.All(char.IsAsciiDigit))
                )
                    return "登录 PIN 须为 4 位数字。";
                if (model.SelectedIndex == 3)
                    return id.Text.Trim().Length == 0 ? "请输入 Online ID。" : null;
                return Convert.TryFromBase64String(id.Text.Trim(), account, out int n) && n == 8
                    ? null
                    : "Account ID 解码后须为 8 字节。";
            })
        )
            return;
        string address = addr.Text.Trim();
        string passcode = login.Text;
        int target = new[] { 1000100, 1000, 900, 800 }[model.SelectedIndex];
        string? online = model.SelectedIndex == 3 ? id.Text.Trim() : null;
        uint code = uint.Parse(pin.Text);
        viewModel.IsPairing = true;
        viewModel.Status = "正在等待主机完成配对…";
        try
        {
            var result = new RegistrationProgress(this).Run(
                address,
                target,
                account,
                online,
                code);
            if (result == null)
            {
                viewModel.Status = "配对未完成。";
                return;
            }
            profile.StoreRegistration(
                address == "255.255.255.255" ? "" : address,
                result with
                {
                    Pin = passcode
                });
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
        if (
            e.ChangedButton == MouseButton.Left
            && ItemsControl.ContainerFromElement(Hosts, e.OriginalSource as DependencyObject)
                is ListViewItem
            && viewModel.ConnectCommand.CanExecute(null)
        )
            viewModel.ConnectCommand.Execute(null);
    }

    private void Connect() =>
        Guard(() =>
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
                if (!form.Accept(() => ValidAddress(input.Text) ? null : "请输入有效的主机地址。"))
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
        var stream = new StreamWindow(profile, host, remote, register) { Owner = this };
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
                if (pausedDiscovery)
                    Guard(ReloadDiscoveryTargets);
            }
        }
        if (stream.EndMessage != null)
            viewModel.Status = stream.EndMessage;
    }

    private void DualSense_Click(object sender, RoutedEventArgs e) =>
        Guard(() => DualSenseSettingsDialog.Edit(this, profile));

    private void Display_Click(object sender, RoutedEventArgs e) =>
        Guard(() => DisplayOptions.Edit(this, profile));

    private void SessionOptions_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            SessionOptionsDialog.Edit(this, profile);
            viewModel.Reload();
        });

    private void About_Click(object sender, RoutedEventArgs e) =>
        Prompt.Show(this, "ChikaiSharp · Windows WPF / .NET 10（基于 chiaki-ng 1.10.1）\n\nchiaki-ng 作者 Street Pea。源自 Florian Markl 的 Chiaki 2.1.1。", "关于 ChikaiSharp");

    private async void RefreshPsn_Click(object sender, RoutedEventArgs e) =>
        await viewModel.RefreshPsn();

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            IsEnabled = false;
            viewModel.ResetRemoteHosts();
            viewModel.Reload();
            if (await PsnLogin.SignIn(this, profile))
            {
                viewModel.UpdatePsnAccount();
                viewModel.Status = "PSN 登录完成，账号 ID 已保存。";
            }
            _ = viewModel.RefreshRemoteHosts();
        }
        catch (Exception ex)
        {
            viewModel.Status = "PSN 登录失败 · " + ex.Message;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void Psn_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.CoreReady)
            return;
        try
        {
            IsEnabled = false;
            // Complete any startup token refresh before an interactive login can replace the account.
            if (viewModel.RemoteQuery is { IsCompleted: false } pending)
            {
                try
                {
                    await pending;
                }
                catch (Exception)
                { /* The interactive request can renew authorization. */
                }
            }
            string token = await PsnLogin.ConnectionToken(this, profile, false);
            if (token.Length == 0)
                return;
            viewModel.UpdatePsnAccount();
            var paired = profile
                .Consoles([])
                .Where(h => h.Registered)
                .DistinctBy(h => h.Mac)
                .ToList();
            viewModel.Status = "正在查询 PSN 主机…";
            var devices = await Psn.DevicesAsync(token, true);
            viewModel.RemoteDevices = devices.Where(d => d.Ps5).ToList();
            viewModel.Reload();
            var choices = (
                from device in devices
                from host in paired
                    .Where(h => device.Ps5 == h.Ps5 && (!h.Ps5 || device.Name == h.Name))
                    .DefaultIfEmpty()
                select (device, host)
            ).ToList();
            var form = new Form(this, "PSN 远程连接", "继续");
            var names = choices
                .Select(c => c.host == null ? c.device.Name + " · 未注册" : c.host.Name + " · " + c.host.Model)
                .ToArray();
            var choice = form.Choice("PSN 主机", names, names[0]);
            IsEnabled = true;
            if (!form.Accept())
                return;
            var selected = choices[choice.SelectedIndex];
            bool register = selected.host == null;
            var targetHost = selected.host
                ?? new ConsoleEntry(selected.device.Name, "", "", "", selected.device.Ps5, false);
            if (register && selected.device.Ps5)
                ChooseRegistration(targetHost, selected.device);
            else
                ShowStream(targetHost, selected.device, register);
            viewModel.Reload();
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

    private void Settings_Click(object sender, RoutedEventArgs e) =>
        Guard(() => VideoSettingsDialog.Edit(this, profile));

    private void OpenProfileFolder_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            System.IO.Directory.CreateDirectory(profile.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(profile.Folder)
            {
                UseShellExecute = true,
            });
        });
}
