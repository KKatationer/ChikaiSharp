using ChikaiSharp.Models;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal static class LocalWake
{
    private const int WakeTimeoutSeconds = 60;

    private static LocalWakeSender CreateSender(ConsoleEntry host, byte[] regKey)
    {
        if (!ulong.TryParse(PairedHost.RegistrationKeyText(regKey), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong credential))
            throw new InvalidOperationException("此主机缺少有效的唤醒凭据。");
        return new LocalWakeSender(host.Address, credential, host.Ps5);
    }

    internal static async Task<HostPower> PrepareAsync(ConsoleEntry host, byte[] regKey, Action<string> status, CancellationToken cancel, Action? wakeSent = null)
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

            using var sender = CreateSender(host, regKey);
            while (!ready.Task.IsCompleted)
            {
                cancel.ThrowIfCancellationRequested();

                var remaining = limit - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"等待主机唤醒超时（{WakeTimeoutSeconds} 秒）。请检查主机的待机联网和网络唤醒设置。");

                sender.Send();
                wakeSent?.Invoke();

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

    internal static void Send(ConsoleEntry host, byte[] regKey)
    {
        using var sender = CreateSender(host, regKey);
        sender.Send();
    }
}