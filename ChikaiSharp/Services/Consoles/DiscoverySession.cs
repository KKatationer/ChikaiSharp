using ChikaiSharp.Models;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal sealed class DiscoverySession(Action<Action> post, Action<List<FoundHost>> changed) : IDisposable
{
    private readonly List<ConsoleDiscovery> listeners = [];
    private readonly SortedDictionary<int, List<FoundHost>> networks = [];

    private bool disposed;

    private SocketException? Listen(int index, string? address, ConsoleEntry? manual = null)
    {
        try
        {
            var listener = new ConsoleDiscovery(address, hosts => Publish(index, hosts, manual));
            listeners.Add(listener);
            return null;
        }
        catch (SocketException ex)
        {
            Trace.WriteLine($"主机发现监听启动失败：{ex.SocketErrorCode}");
            return ex;
        }
    }

    private void ListenOnAdapters()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                !adapter.SupportsMulticast ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                !adapter.Supports(NetworkInterfaceComponent.IPv6))
                continue;

            try
            {
                if (adapter.GetIPProperties().GetIPv6Properties()?.Index is > 0 and var index)
                    Listen(index, $"ff02::1%{index}");
            }
            catch (NetworkInformationException ex)
            {
                Trace.WriteLine($"读取 IPv6 网卡失败：{ex.ErrorCode}");
            }
        }
    }

    internal void Publish(int index, List<FoundHost> hosts, ConsoleEntry? manual = null)
    {
        post(() =>
        {
            if (disposed)
                return;

            networks[index] = manual == null
                ? hosts
                : hosts.Where(host => host.Ps5 == manual.Ps5 && host.Mac.Equals(manual.Mac, StringComparison.OrdinalIgnoreCase))
                    .Select(host => host with { Address = manual.Address })
                    .ToList();

            var snapshot = networks.Values
                .SelectMany(network => network)
                .DistinctBy(host => host.Mac.Length == 0 ? host.Address : host.Mac, StringComparer.OrdinalIgnoreCase)
                .ToList();
            changed(snapshot);
        });
    }

    internal bool Start(IEnumerable<ConsoleEntry> targets, bool scanLan = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (listeners.Count != 0)
            throw new InvalidOperationException("主机发现已启动。");

        bool started = false;
        try
        {
            var error = scanLan ? Listen(0, null) : null;
            foreach (var target in targets.Where(host => host.Registered && host.ManualIndex > 0))
            {
                var manualError = Listen(-target.ManualIndex, target.Address, target);
                error ??= manualError;
            }

            if (scanLan)
                ListenOnAdapters();

            if (listeners.Count == 0 && error != null)
                throw error;

            started = true;
            return listeners.Count != 0;
        }
        finally
        {
            if (!started)
                Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var listener in listeners)
            listener.Dispose();

        listeners.Clear();
        networks.Clear();
    }
}