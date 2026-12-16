using System.Net.Sockets;
using System.Net.NetworkInformation;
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
    private readonly Action restoreGeometry;
    private readonly List<ConsoleDiscovery> services = [];
    private readonly SortedDictionary<int, List<FoundHost>> networks = [];
    private int generation;
    private Profile profile => viewModel.Profile;
    private ConsoleEntry? Selected => viewModel.SelectedHost;

    public MainWindow()
    {
        viewModel = new MainWindowViewModel(
            new Profile(),
            Connect,
            Pair,
            Delete,
            Forget,
            EditPin
        );
        DataContext = viewModel;
        InitializeComponent();
        restoreGeometry = StreamGeometry.Attach(this, () => profile, "geometry");
        Loaded += (_, _) =>
        {
            try
            {
                viewModel.Reload();
                Native.Check(Native.wpf_init());
                viewModel.CoreReady = true;
                viewModel.DiscoveryEnabled = !profile
                    .Setting("auto_discovery", "true")
                    .Equals("false", StringComparison.OrdinalIgnoreCase);
                if (viewModel.DiscoveryEnabled)
                    StartDiscovery();
                _ = viewModel.RefreshRemoteHosts();
                if (profile.AutoConnectMac.Length != 0)
                    Dispatcher.InvokeAsync(() => Guard(AutoConnect));
                else
                    Dispatcher.InvokeAsync(() => Guard(FirstRun));
            }
            catch (Exception ex)
            {
                viewModel.Status = "C 核心启动失败 · " + ex.Message;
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
        if (Prompt.Show(this, "退出 ChikaiSharp？", "退出", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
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
            var answer = Prompt.Show(
                this,
                "登录 PSN 以自动注册主机并从外网连接？\n\n选择“取消”可在下次启动时提醒。",
                "PSN 远程游玩",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question
            );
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
        panel.Children.Add(
            new Button
            {
                Content = "取消",
                IsCancel = true,
                Margin = new Thickness(0, 16, 0, 0),
            }
        );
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
            var found = items.Find(h =>
                h.Mac == target.Mac && h.Ps5 == target.Ps5 && h.Power != HostPower.Unknown
            );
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
            return await Psn.DevicesAsync(token, !target.Ps5, cancel);
        }
        waiting.Loaded += async (_, _) =>
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ConsoleEntry? Local()
                {
                    var found = viewModel.Discovered.FirstOrDefault(h =>
                        h.Mac == target.Mac && h.Ps5 == target.Ps5 && h.Power != HostPower.Unknown
                    ) ?? directedResult;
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
                        if (host == null && target.Address.Length == 0 && !viewModel.HasPsnCredentials())
                            devices = await InteractiveDevices();
                    }
                    catch (PsnLogin.AuthorizationExpired) when (target.Address.Length == 0)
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
            if (target.Address.Length > 0 && services.Count == 0)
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
        int current = ++generation;
        SocketException? Start(int index, string? address, ConsoleEntry? manual = null)
        {
            void Changed(List<FoundHost> hosts)
            {
                var snapshot = hosts;
                if (manual != null)
                    snapshot = snapshot
                        .Where(h => h.Mac == manual.Mac && h.Ps5 == manual.Ps5)
                        .Select(h => h with { Address = manual.Address })
                        .ToList();
                Dispatcher.BeginInvoke(() =>
                {
                    if (current != generation)
                        return;
                    networks[index] = snapshot;
                    viewModel.Discovered = networks
                        .Values.SelectMany(hosts => hosts)
                        .DistinctBy(host => host.Mac.Length == 0 ? host.Address : host.Mac)
                        .ToList();
                    Guard(viewModel.Reload);
                });
            }
            try
            {
                services.Add(new ConsoleDiscovery(address, Changed));
                return null;
            }
            catch (SocketException ex)
            {
                return ex;
            }
        }
        var ipv4Error = Start(0, null);
        foreach (var manual in profile.Consoles([]).Where(h => h.Registered && h.ManualIndex > 0))
            Start(-manual.ManualIndex, manual.Address, manual);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (
                adapter.OperationalStatus != OperationalStatus.Up
                || !adapter.SupportsMulticast
                || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || !adapter.Supports(NetworkInterfaceComponent.IPv6)
            )
                continue;
            try
            {
                if (adapter.GetIPProperties().GetIPv6Properties()?.Index is > 0 and var index)
                    Start(index, $"ff02::1%{index}");
            }
            catch (NetworkInformationException)
            { /* The adapter was removed. */
            }
        }
        if (services.Count == 0 && ipv4Error != null)
            throw ipv4Error;
        viewModel.Status = "正在发现局域网内的 PS4 和 PS5。";
    }

    private void ReloadDiscoveryTargets()
    {
        if (viewModel.CoreReady && viewModel.DiscoveryEnabled)
        {
            StopDiscovery();
            StartDiscovery();
        }
        viewModel.Reload();
    }

    private void StopDiscovery()
    {
        generation++;
        foreach (var service in services)
            service.Dispose();
        services.Clear();
        networks.Clear();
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
            if (viewModel.DiscoveryEnabled)
                StartDiscovery();
            else
            {
                StopDiscovery();
                viewModel.Discovered.Clear();
                viewModel.Reload();
                viewModel.Status = "自动发现已暂停。";
            }
        });

    private static bool ValidAddress(string address) =>
        Uri.CheckHostName(address.Trim()) != UriHostNameType.Unknown;

    private void Add_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            var form = new Form(this, "添加手动地址", "保存");
            var address = form.Text("IP 地址或主机名", Selected?.Address ?? "");
            var registered = profile
                .Consoles([])
                .Where(c => c.Registered)
                .DistinctBy(c => c.Mac)
                .ToList();
            var choices = new[] { "暂不关联" }
                .Concat(registered.Select(c => c.Name + " · " + c.Mac))
                .ToArray();
            int index = registered.FindIndex(c => c.Mac == Selected?.Mac) + 1;
            var host = form.Choice("关联已注册主机", choices, choices[index]);
            if (
                !form.Accept(() =>
                    ValidAddress(address.Text) ? null : "请输入有效的 IP 地址或主机名。"
                )
            )
                return;
            profile.AddManual(
                address.Text.Trim(),
                host.SelectedIndex == 0 ? "" : registered[host.SelectedIndex - 1].Mac
            );
            ReloadDiscoveryTargets();
        });

    private void Delete() =>
        Guard(() =>
        {
            if (Selected is not { } host)
                return;
            if (host.CanHide)
            {
                if (
                    Prompt.Show(
                        this,
                        $"隐藏 {host.DisplayName}？可在“已隐藏主机”中恢复。",
                        "隐藏主机",
                        MessageBoxButton.YesNo
                    ) != MessageBoxResult.Yes
                )
                    return;
                profile.SetHidden(host.Mac, host.Name, addIfMissing: true);
            }
            else if (host.ManualIndex > 0)
            {
                if (
                    Prompt.Show(
                        this,
                        $"删除手动地址 {host.DisplayAddress}？",
                        "删除地址",
                        MessageBoxButton.YesNo
                    ) != MessageBoxResult.Yes
                )
                    return;
                profile.RemoveManual(host.ManualIndex);
                ReloadDiscoveryTargets();
                return;
            }
            viewModel.Reload();
        });

    private void Forget() =>
        Guard(() =>
        {
            if (Selected is not { Registered: true } host)
                return;
            if (
                Prompt.Show(
                    this,
                    $"删除 {host.DisplayName} 在当前配置中的配对记录？再次串流需要重新配对。",
                    "删除配对记录",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No
                ) != MessageBoxResult.Yes
            )
                return;
            profile.RemoveRegistration(host.Mac);
            ReloadDiscoveryTargets();
        });

    private void ClearPsn_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (
                Prompt.Show(
                    this,
                    "清除当前配置保存的 PSN 登录信息和账号 ID？",
                    "清除 PSN 凭据",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No
                ) != MessageBoxResult.Yes
            )
                return;
            viewModel.ResetRemoteHosts();
            profile.ClearPsn();
            viewModel.Reload();
            viewModel.Status = "已清除当前配置的 PSN 凭据。";
        });

    private void EditPin() =>
        Guard(() =>
        {
            if (Selected is not { Registered: true } host)
                return;
            var form = new Form(this, "设置登录 PIN · " + host.DisplayName, "保存");
            var input = form.Pin("主机登录 PIN（4 位数字）");
            if (
                !form.Accept(() =>
                    input.Password.Length == 4 && input.Password.All(char.IsAsciiDigit)
                        ? null
                        : "请输入 4 位数字。"
                )
            )
                return;
            profile.SetConsolePin(host.Mac, input.Password);
            viewModel.Status = "登录 PIN 已保存，下次连接时使用。";
        });

    private void Hidden_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            var entries = profile
                .HiddenConsoles()
                .OrderBy(h => h.Value)
                .ThenBy(h => h.Key)
                .ToArray();
            if (entries.Length == 0)
            {
                viewModel.Status = "当前配置没有已隐藏主机。";
                return;
            }
            bool privacy = profile
                .Setting("streamer_mode", "false")
                .Equals("true", StringComparison.OrdinalIgnoreCase);
            var labels = entries
                .Select(h =>
                    privacy
                        ? (h.Value.Length == 0 ? "未命名主机" : h.Value)
                        : $"{h.Value} · {h.Key}"
                )
                .ToArray();
            var form = new Form(this, "已隐藏主机", "恢复显示");
            var choice = form.Choice("选择要恢复的主机", labels, labels[0]);
            if (!form.Accept())
                return;
            profile.SetHidden(entries[choice.SelectedIndex].Key, null);
            viewModel.Reload();
            viewModel.Status = "已恢复显示，发现该主机时会出现在列表中。";
        });

    private void Pair() =>
        Guard(() =>
        {
            var host = Selected;
            var device =
                host == null
                    ? null
                    : Psn.RegistrationDevice(host, profile.Consoles(viewModel.Discovered), viewModel.RemoteDevices);
            if (host != null && device != null)
                ChooseRegistration(host, device);
            else
                PairHost(host);
        });

    private void ChooseRegistration(ConsoleEntry host, RemoteConsole device)
    {
        var registration = new Form(this, "注册 " + device.Name, "继续");
        var method = registration.Choice(
            "注册方式",
            new[] { "通过 PSN 自动注册", "使用主机上的配对码" },
            "通过 PSN 自动注册"
        );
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
        var model = form.Choice(
            "主机系统",
            models,
            targetHost?.Ps5 == false ? models[1] : models[0]
        );
        var id = form.Text(
            "PSN Account ID（Base64）／旧版 PS4 的 Online ID",
            profile.Setting("psn_account_id", "")
        );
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
                    id.Text = profile.Setting("psn_account_id", "");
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
                !query.Accept(() =>
                    string.IsNullOrWhiteSpace(onlineId.Text) ? "请输入在线 ID。" : null
                )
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
        string address = addr.Text.Trim(),
            passcode = login.Text;
        int target = new[] { 1000100, 1000, 900, 800 }[model.SelectedIndex];
        string? online = model.SelectedIndex == 3 ? id.Text.Trim() : null;
        uint code = uint.Parse(pin.Text),
            consolePin = passcode.Length == 0 ? 0 : uint.Parse(passcode);
        viewModel.IsPairing = true;
        viewModel.Status = "正在等待主机完成配对…";
        try
        {
            bool broadcast = address == "255.255.255.255";
            var result = new RegistrationProgress(this).Run(
                address,
                target,
                account,
                online,
                code,
                consolePin,
                broadcast
            );
            if (!result.HasValue)
            {
                viewModel.Status = "配对未完成。";
                return;
            }
            profile.StoreRegistration(broadcast ? "" : address, result.Value, passcode);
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
            ItemsControl.ContainerFromElement(Hosts, e.OriginalSource as DependencyObject)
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
            ShowStream(host with { Address = address });
        });

    private void ShowStream(ConsoleEntry host, RemoteConsole? remote = null, bool register = false)
    {
        var stream = new StreamWindow(profile, host, remote, register)
        {
            Owner = this,
        };
        bool pausedDiscovery = false;
        void PauseDiscovery()
        {
            if (services.Count == 0)
                return;
            StopDiscovery();
            pausedDiscovery = true;
        }
        stream.StreamConnected += PauseDiscovery;
        stream.PowerChangeSent += () => _ = viewModel.TrackPowerChange(host.Mac);
        try
        {
            if (remote != null)
                PauseDiscovery();
            stream.ShowDialog();
        }
        finally
        {
            if (pausedDiscovery && viewModel.DiscoveryEnabled && IsVisible)
                Guard(StartDiscovery);
        }
        if (stream.EndMessage != null)
            viewModel.Status = stream.EndMessage;
    }

    private void RenderSettings_Click(object sender, RoutedEventArgs e) =>
        Guard(() => RenderSettings.Edit(this, profile));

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
        Prompt.Show(
            this,
            "ChikaiSharp · Windows WPF / .NET 10（基于 chiaki-ng 1.10.1）\n\nchiaki-ng 作者 Street Pea。源自 Florian Markl 的 Chiaki 2.1.1。",
            "关于 ChikaiSharp"
        );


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
                viewModel.Status = "PSN 登录完成，账号 ID 已保存到当前配置。";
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
                .Select(c =>
                    c.host == null
                        ? c.device.Name + " · 未注册"
                        : c.host.Name + " · " + c.host.Model
                )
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
            viewModel.Status = "PSN 连接失败 · " + ex.Message;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) =>
        Guard(() => VideoSettingsDialog.Edit(this, profile));

    private void ApplyProfile(Profile next)
    {
        StopDiscovery();
        viewModel.ChangeProfile(next);
        restoreGeometry();
        viewModel.Reload();
        if (viewModel.CoreReady)
            _ = viewModel.RefreshRemoteHosts();
        viewModel.DiscoveryEnabled = !profile
            .Setting("auto_discovery", "true")
            .Equals("false", StringComparison.OrdinalIgnoreCase);
        if (viewModel.CoreReady && viewModel.DiscoveryEnabled)
            StartDiscovery();
        else
            viewModel.Status = "自动发现已暂停。";
    }

    private void CreateProfile_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            var form = new Form(this, "新建配置", "创建并切换");
            var name = form.Text("配置名称");
            if (form.Accept(() => string.IsNullOrWhiteSpace(name.Text) ? "请输入名称。" : null))
                ApplyProfile(profile.ChangeProfile(name.Text.Trim(), create: true));
        });

    private void SwitchProfile_Click(object sender, RoutedEventArgs e) =>
        Guard(() => SelectProfile(false));

    private void DeleteProfile_Click(object sender, RoutedEventArgs e) =>
        Guard(() => SelectProfile(true));

    private void ExportProfile_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "chiaki-ng 配置 (*.ini)|*.ini",
                DefaultExt = ".ini",
                FileName = "ChikaiSharp.ini",
            };
            if (dialog.ShowDialog(this) == true)
            {
                profile.Export(dialog.FileName);
                viewModel.Status = "配置已导出。";
            }
        });

    private void ImportProfile_Click(object sender, RoutedEventArgs e) =>
        Guard(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "chiaki-ng 配置 (*.ini)|*.ini",
            };
            if (dialog.ShowDialog(this) != true)
                return;
            var values = QtSettingsFile.Read(dialog.FileName);
            string name = values.GetValueOrDefault("settings/this_profile") as string ?? "";
            if (
                Prompt.Show(
                    this,
                    $"导入并替换配置“{(name.Length == 0 ? "默认配置" : name)}”的设置与配对记录？",
                    "导入配置",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No
                ) != MessageBoxResult.Yes
            )
                return;
            ApplyProfile(profile.Import(values));
            viewModel.Status = "配置已导入。";
        });

    private void SelectProfile(bool delete)
    {
        var names = profile
            .ProfileNames()
            .Where(n =>
                !delete
                || (n.Length > 0 && !n.Equals(profile.Name, StringComparison.OrdinalIgnoreCase))
            )
            .ToList();
        if (names.Count == 0)
        {
            viewModel.Status = "没有可删除的其他配置。";
            return;
        }
        var form = new Form(this, delete ? "删除配置" : "切换配置", delete ? "删除" : "切换");
        var labels = names.Select(n => n.Length == 0 ? "默认配置" : n).ToArray();
        var selected = form.Choice("配置名称", labels, labels[0]);
        selected.SelectedIndex = Math.Max(0, names.IndexOf(profile.Name));
        if (!form.Accept())
            return;
        string name = names[selected.SelectedIndex];
        if (
            delete
            && Prompt.Show(
                this,
                $"删除 {name} 以及其中的配对记录和设置？",
                "删除配置",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No
            ) != MessageBoxResult.Yes
        )
            return;
        ApplyProfile(profile.ChangeProfile(name, delete: delete));
    }
}
