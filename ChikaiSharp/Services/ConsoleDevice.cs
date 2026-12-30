using ChikaiSharp.Models;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ChikaiSharp.Services;

internal sealed class ConsoleDevice(ConsoleEntry host, byte[] regKey, byte[] key, Action<string> status, Action wakeSent)
{
    private const int WakeTimeoutSeconds = 60;

    private static readonly string[] RemoteStages =
    [
        "正在探测网络…",
        "正在创建 PSN 会话…",
        "正在联系主机…",
        "正在建立控制连接…",
        "PSN 未能启动目标主机的远程游玩服务。",
        "已联系 PSN，但当前网络无法连通主机。",
    ];

    private bool waiting;
    private bool connecting;

    internal StreamingSession? Current { get; private set; }

    internal LocalSession? Session => Current?.Network;

    internal Task Stopped { get; private set; } = Task.CompletedTask;

    internal bool Connected { get; private set; }

    internal HostPower Power { get; private set; } = host.Power;

    private static void CheckAccount(Profile profile, byte[] account)
    {
        if (Convert.ToBase64String(account) != profile.Setting("psn_account_id", ""))
            throw new InvalidOperationException("PSN 账号已更换，请返回主机列表重新选择目标主机。");
    }

    private async Task ConnectLocalAsync(bool resuming, Action<LocalSessionRequest, byte[], byte[]> start, Func<Task> release, CancellationToken cancel)
    {
        waiting |= resuming;
        var current = Begin(cancel);
        var target = resuming ? host with { Power = HostPower.Unknown } : host;
        var initial = await PrepareAsync(target, regKey, status, current.Token, wakeSent);
        current.Token.ThrowIfCancellationRequested();
        await RequestSessionAsync(initial, current, start, release, cancel);
    }

    private bool ShouldRetry(SessionEvent kind)
    {
        return kind == SessionEvent.StartFailed
            || (waiting && kind is SessionEvent.Ended or SessionEvent.Busy);
    }

    private async Task RequestSessionAsync(HostPower initial, StreamingSession current, Action<LocalSessionRequest, byte[], byte[]> start, Func<Task> release, CancellationToken cancel)
    {
        Power = initial == HostPower.Standby ? HostPower.Ready : initial;
        status("正在连接…");
        var warmup = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(initial == HostPower.Unknown ? 35 : 20);
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            LocalSessionRequest? request = null;
            string? error = null;
            try
            {
                request = await LocalSessionRequest.OpenWhenAvailableAsync(
                    host.Address,
                    host.Ps5,
                    regKey,
                    WaitingForRelease,
                    current.Token);
            }
            catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
            {
                error = ex.Message;
            }
            current.Token.ThrowIfCancellationRequested();
            if (request != null)
            {
                start(request, regKey, key);
                var result = await current.Startup.WaitAsync(cancel);
                if (!ShouldRetry(result.Kind))
                    return;
                error = result.Detail ?? "会话请求失败";
                await release();
            }
            cancel.ThrowIfCancellationRequested();
            if (warmup.Elapsed >= limit)
            {
                status(initial switch
                {
                    HostPower.Unknown => "手动地址未回应电源查询，发送唤醒后仍无法连接。请检查主机的待机联网、网络唤醒设置及地址是否仍然有效。",
                    HostPower.Standby => "主机已上线，但远程游玩服务尚未就绪。",
                    _ => "主机在线，但远程游玩服务未接受连接 · " + error,
                });
                return;
            }
            if (waiting && initial == HostPower.Ready)
                WaitingForRelease();
            else if (initial == HostPower.Unknown)
            {
                Wake(host.Address, Credential(regKey), host.Ps5);
                wakeSent();
                status("主机未回应电源查询，已向配对地址发送唤醒，正在等待远程游玩服务…");
            }
            else
                status(initial == HostPower.Standby ? "主机已上线，正在等待远程游玩服务…" : "正在重试本地串流连接…");
            await Task.Delay(1000, cancel);
            if (request != null)
                current = Begin(cancel);
        }
    }

    private static ulong Credential(byte[] regKey)
    {
        if (!ulong.TryParse(PairedHost.RegistrationKeyText(regKey), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong credential))
            throw new InvalidOperationException("此主机缺少有效的唤醒凭据。");
        return credential;
    }

    private static async Task<HostPower> PrepareAsync(ConsoleEntry host, byte[] regKey, Action<string> status, CancellationToken cancel, Action wakeSent)
    {
        if (host.Power == HostPower.Ready)
            return HostPower.Ready;

        var observed = new TaskCompletionSource<HostPower>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPAddress.TryParse(host.Address, out var expectedIp);

        void Changed(List<FoundHost> hosts)
        {
            foreach (var found in hosts)
            {
                if (!found.Mac.Equals(host.Mac, StringComparison.OrdinalIgnoreCase) || found.Ps5 != host.Ps5)
                    continue;

                if (expectedIp != null && (!IPAddress.TryParse(found.Address, out var ip) || !ip.Equals(expectedIp)))
                    continue;

                if (found.Power == HostPower.Ready)
                    ready.TrySetResult();

                if (found.Power is HostPower.Ready or HostPower.Standby)
                    observed.TrySetResult(found.Power);
            }
        }

        ConsoleDiscovery watcher;
        try
        {
            watcher = new ConsoleDiscovery(host.Address, Changed);
        }
        catch (SocketException) when (host.Power != HostPower.Standby)
        {
            return HostPower.Unknown;
        }

        try
        {
            if (host.Power != HostPower.Standby)
            {
                status("正在查询主机电源状态…");

                await Task.WhenAny(observed.Task, Task.Delay(TimeSpan.FromSeconds(2.5), cancel));
                cancel.ThrowIfCancellationRequested();

                if (!observed.Task.IsCompleted)
                    return HostPower.Unknown;

                if (await observed.Task == HostPower.Ready)
                    return HostPower.Ready;
            }

            status("正在唤醒主机，等待主机上线…");

            var clock = Stopwatch.StartNew();
            var limit = TimeSpan.FromSeconds(WakeTimeoutSeconds);
            cancel.ThrowIfCancellationRequested();

            if (ready.Task.IsCompleted)
                return HostPower.Standby;

            using var sender = OpenSender(host.Address, Credential(regKey), host.Ps5, out var endpoint, out var packet);
            while (!ready.Task.IsCompleted)
            {
                cancel.ThrowIfCancellationRequested();

                var remaining = limit - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"等待主机唤醒超时（{WakeTimeoutSeconds} 秒）。请检查主机的待机联网和网络唤醒设置。");

                sender.Send(packet, endpoint);
                wakeSent();

                var retry = Task.Delay(TimeSpan.FromSeconds(Math.Min(1, remaining.TotalSeconds)), cancel);
                await Task.WhenAny(ready.Task, retry);
                cancel.ThrowIfCancellationRequested();
            }
            return HostPower.Standby;
        }
        finally
        {
            watcher.Dispose();
        }
    }

    private static UdpClient OpenSender(string address, ulong credential, bool ps5, out IPEndPoint endpoint, out byte[] packet)
    {
        var family = ConsoleDiscovery.Family(address);
        var target = Dns.GetHostAddresses(address, family).First();
        endpoint = new IPEndPoint(target, ps5 ? 9302 : 987);
        var message = FormattableString.Invariant($"WAKEUP * HTTP/1.1\nclient-type:vr\nauth-type:R\nmodel:w\napp-type:r\nuser-credential:{credential}\ndevice-discovery-protocol-version:{(ps5 ? ConsoleDiscovery.Ps5Protocol : ConsoleDiscovery.Ps4Protocol)}\n\0");
        packet = Encoding.ASCII.GetBytes(message);
        return ConsoleDiscovery.OpenSocket(family);
    }

    internal static void Wake(string address, ulong credential, bool ps5)
    {
        using var sender = OpenSender(address, credential, ps5, out var endpoint, out var packet);
        sender.Send(packet, endpoint);
    }

    internal StreamingSession Begin(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (Current != null || !Stopped.IsCompletedSuccessfully)
            throw new InvalidOperationException("主机已有连接或仍在释放资源。");

        Current = new StreamingSession(cancel);
        return Current;
    }

    internal void WaitingForRelease()
    {
        waiting = true;
        status("正在等待主机释放上一次远程游玩会话…");
    }

    internal async Task ConnectAsync(bool resuming, Action<LocalSessionRequest, byte[], byte[]> start, Func<Task> release, CancellationToken cancel)
    {
        if (connecting || Current != null)
            throw new InvalidOperationException("主机已有连接。");

        connecting = true;
        try
        {
            await ConnectLocalAsync(resuming, start, release, cancel);
        }
        finally
        {
            connecting = false;
            waiting = false;
        }
    }

    internal async Task ConnectRemoteAsync(Profile profile, RemoteConsole device, bool saveRegistration, int? udpBindings, Func<CancellationToken, Task<string>> login, Action<int> stageChanged, Action<LocalSessionRequest, byte[], byte[]> start, CancellationToken cancel)
    {
        if (connecting)
            throw new InvalidOperationException("主机已有连接。");

        var session = Begin(cancel);
        var token = session.Token;
        var account = new byte[8];
        if (!Convert.TryFromBase64String(profile.Setting("psn_account_id", ""), account, out int size)
            || size != account.Length)
            throw new FormatException("PSN Account ID 无效，请重新登录。");

        status("正在通过 PSN 建立连接…");
        string access = await login(token);
        token.ThrowIfCancellationRequested();
        if (access.Length == 0)
        {
            status("已取消 PSN 登录。");
            return;
        }

        CheckAccount(profile, account);
        var remote = session.CreateRemote(access, udpBindings ?? Psn.BindingCount(profile));
        bool negotiating = true;
        IProgress<int> progress = new Progress<int>(stage =>
        {
            if (!negotiating || Current != session || token.IsCancellationRequested)
                return;

            status(RemoteStages[stage]);
            stageChanged(stage);
        });

        void Report(int stage)
        {
            if ((uint)stage >= RemoteStages.Length)
                throw new InvalidOperationException("PSN 连接阶段无效。");

            progress.Report(stage);
        }

        PairedHost registration;
        try
        {
            registration = await remote.ConnectAsync(
                device.Uid,
                host.Ps5,
                account,
                host.Mac,
                Report,
                token);
        }
        finally
        {
            negotiating = false;
        }

        token.ThrowIfCancellationRequested();
        CheckAccount(profile, account);
        var request = await OpenRemoteAsync(profile, registration, saveRegistration, remote.OpenAsync, token);
        token.ThrowIfCancellationRequested();
        CheckAccount(profile, account);
        start(request, registration.RegKey, registration.Key);
    }

    internal Task<LocalSessionRequest> OpenRemoteAsync(Profile profile, PairedHost registration, bool saveRegistration,
        Func<byte[], Action, CancellationToken, Task<LocalSessionRequest>> open, CancellationToken token)
    {
        if (saveRegistration)
        {
            string mac = Convert.ToHexString(registration.Mac);
            if (!profile.Consoles([]).Any(entry => entry.Registered && entry.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase)))
                profile.StoreRegistration("", registration);

            status($"已注册 {registration.Name}，正在通过 PSN 连接…");
        }
        else
            status("正在协商 PSN 远程会话…");

        return open(registration.RegKey, WaitingForRelease, token);
    }

    internal bool Accept(StreamingSession source, SessionEvent kind, string? detail)
    {
        if (source != Current || source.Network == null || source.Token.IsCancellationRequested)
            return false;

        if (kind == SessionEvent.Connected)
        {
            Connected = true;
            Power = HostPower.Ready;
        }

        bool firstResult = source.TryReportStartup(kind, detail);
        return !(firstResult && connecting && ShouldRetry(kind));
    }

    internal Task DisconnectAsync()
    {
        var current = Current;
        if (current == null)
            return Stopped;

        Current = null;
        Connected = false;
        Stopped = current.StopAsync();
        return Stopped;
    }

    internal int Standby()
    {
        return Session?.Command(LanControl.UiCommand.Standby) ?? -1;
    }

    internal int PressHome()
    {
        return Session?.Command(LanControl.UiCommand.Home) ?? -1;
    }

    internal int Login(string pin)
    {
        return Session?.Command(LanControl.UiCommand.LoginPin, Encoding.ASCII.GetBytes(pin)) ?? -1;
    }

    internal int SetMicrophone(bool enable, string device, out bool active)
    {
        active = false;
        return Current?.SetMicrophone(enable, device, out active) ?? -1;
    }
}