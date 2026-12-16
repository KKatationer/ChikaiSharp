using System.Diagnostics;
using System.Globalization;
using System.Net;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal static class LocalWake
{
    internal static void Send(ConsoleEntry host, byte[] regKey)
    {
        if (
            !ulong.TryParse(
                Native.CString(regKey),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out ulong credential
            )
        )
            throw new InvalidOperationException("此主机缺少有效的唤醒凭据。");
        ConsoleDiscovery.Wake(host.Address, credential, host.Ps5);
    }

    // A manual address can support Remote Play even when discovery is filtered.
    internal static async Task<HostPower> PrepareAsync(
        ConsoleEntry host,
        byte[] regKey,
        Action<string> status,
        CancellationToken cancel,
        Action? wakeSent = null
    )
    {
        if (host.Power == HostPower.Ready)
            return HostPower.Ready;
        var observed = new TaskCompletionSource<HostPower>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPAddress.TryParse(host.Address, out var expectedIp);
        void Changed(List<FoundHost> hosts)
        {
            foreach (var found in hosts)
            {
                if (
                    !found.Mac.Equals(host.Mac, StringComparison.OrdinalIgnoreCase)
                    || found.Ps5 != host.Ps5
                )
                    continue;
                if (
                    expectedIp != null
                    && (!IPAddress.TryParse(found.Address, out var ip) || !ip.Equals(expectedIp))
                )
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
        catch (System.Net.Sockets.SocketException) when (host.Power != HostPower.Standby)
        {
            return HostPower.Unknown;
        }
        try
        {
            if (host.Power != HostPower.Standby)
            {
                status("正在查询主机电源状态…");
                try
                {
                    if (
                        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2.5), cancel)
                        == HostPower.Ready
                    )
                        return HostPower.Ready;
                }
                catch (TimeoutException)
                {
                    return HostPower.Unknown;
                }
            }
            status("正在唤醒主机，等待主机上线…");
            var clock = Stopwatch.StartNew();
            var limit = TimeSpan.FromSeconds(25);
            while (!ready.Task.IsCompleted)
            {
                cancel.ThrowIfCancellationRequested();
                var remaining = limit - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException(
                        "等待主机唤醒超时（25 秒）。请检查主机的待机联网和网络唤醒设置。"
                    );
                Send(host, regKey);
                wakeSent?.Invoke();
                try
                {
                    await ready.Task.WaitAsync(
                        TimeSpan.FromSeconds(Math.Min(1, remaining.TotalSeconds)),
                        cancel
                    );
                }
                catch (TimeoutException)
                { /* Resend until the selected console reports READY. */
                }
            }
            return HostPower.Standby;
        }
        finally
        {
            watcher.Dispose();
        }
    }
}
