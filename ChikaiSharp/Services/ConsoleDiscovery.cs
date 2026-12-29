using ChikaiSharp.Models;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace ChikaiSharp.Services;

internal sealed class ConsoleDiscovery : IDisposable
{
    internal const string Ps4Protocol = "00020020";
    internal const string Ps5Protocol = "00030010";

    private readonly CancellationTokenSource lifetime = new();
    private readonly Task worker;

    internal ConsoleDiscovery(string? address, Action<List<FoundHost>> changed)
    {
        AddressFamily family = Family(address);
        var udp = OpenSocket(family);
        worker = Task.Run(async () =>
        {
            using (udp)
            {
                try
                {
                    await WatchAsync(udp, address, changed, lifetime.Token);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
        });
    }

    private static HashSet<int> OccupiedPorts(AddressFamily family)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners()
                .Where(ep => ep.AddressFamily == family && ep.Port is >= 9303 and <= 9319)
                .Select(ep => ep.Port).ToHashSet();
        }
        catch (NetworkInformationException ex)
        {
            System.Diagnostics.Debug.WriteLine($"无法查询 UDP 端口，改为直接绑定：{ex.Message}");
            return [];
        }
    }

    private static async Task WatchAsync(UdpClient udp, string? address, Action<List<FoundHost>> changed, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(3);
        var hosts = new Dictionary<string, (FoundHost Host, int Round)>();
        var target = address == null ? IPAddress.Broadcast : null;
        Task<UdpReceiveResult>? pendingReceive = null;

        for (int round = 0; ; round++)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var nextRound = Task.Delay(interval, cancellationToken);
            var expired = hosts.Where(pair => round - pair.Value.Round > 3).ToArray();
            foreach (var pair in expired)
                hosts.Remove(pair.Key);

            if (expired.Length > 0)
                changed([.. hosts.Values.Select(value => value.Host)]);

            try
            {
                if (target == null)
                {
                    var addresses = await Dns.GetHostAddressesAsync(address!, Family(address), cancellationToken);
                    target = addresses.FirstOrDefault()
                        ?? throw new SocketException((int)SocketError.HostNotFound);
                }

                foreach (bool ps5 in new[] { false, true })
                {
                    var protocol = ps5 ? Ps5Protocol : Ps4Protocol;
                    var message = Encoding.ASCII.GetBytes($"SRCH * HTTP/1.1\ndevice-discovery-protocol-version:{protocol}\n\0");
                    await udp.SendAsync(message, new IPEndPoint(target, ps5 ? 9302 : 987), cancellationToken);
                }

                while (!nextRound.IsCompleted)
                {
                    pendingReceive ??= udp.ReceiveAsync(cancellationToken).AsTask();

                    var finished = await Task.WhenAny(pendingReceive, nextRound);
                    if (cancellationToken.IsCancellationRequested)
                        return;

                    if (finished == nextRound)
                        break;

                    var completed = pendingReceive;
                    pendingReceive = null;
                    UdpReceiveResult reply;
                    try
                    {
                        reply = await completed;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        continue;
                    }

                    var host = Parse(reply);
                    if (host == null)
                        continue;

                    var known = hosts.TryGetValue(host.Mac, out var previous);
                    if (!known && hosts.Count >= 32)
                        continue;

                    hosts[host.Mac] = (host, round);
                    if (!known || previous.Host != host)
                        changed([.. hosts.Values.Select(value => value.Host)]);
                }
            }
            catch (SocketException ex)
            {
                Debug.WriteLine($"局域网发现失败，下轮重试：{ex.SocketErrorCode}");
                await nextRound;
            }
        }
    }

    private static FoundHost? Parse(UdpReceiveResult reply)
    {
        var lines = Encoding.UTF8.GetString(reply.Buffer).TrimEnd('\0').Split('\n');
        var status = lines[0].TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (status.Length < 2 ||
            !status[0].StartsWith("HTTP/1.", StringComparison.Ordinal) ||
            !int.TryParse(status[1], out int code))
            return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon]] = line[(colon + 1)..].Trim();
        }

        if (!headers.TryGetValue("host-id", out string? mac) || mac.Length == 0)
            return null;

        return new FoundHost(
            reply.RemoteEndPoint.Address.ToString(),
            headers.GetValueOrDefault("host-name", ""),
            mac.ToUpperInvariant(),
            headers.GetValueOrDefault("device-discovery-protocol-version") == Ps5Protocol,
            code switch
            {
                200 => HostPower.Ready,
                620 => HostPower.Standby,
                _ => HostPower.Unknown,
            },
            headers.GetValueOrDefault("running-app-name", ""))
        {
            TitleId = headers.GetValueOrDefault("running-app-titleid", ""),
        };
    }

    internal static AddressFamily Family(string? address) => address?.Contains(':') == true ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

    internal static UdpClient OpenSocket(AddressFamily family)
    {
        var udp = new UdpClient(family);
        try
        {
            if (family == AddressFamily.InterNetwork)
                udp.EnableBroadcast = true;

            var any = family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
            var occupied = OccupiedPorts(family);

            for (int port = 9303; port <= 9319; port++)
            {
                if (occupied.Contains(port))
                    continue;

                try
                {
                    udp.Client.Bind(new IPEndPoint(any, port));
                    return udp;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { }
            }
            udp.Client.Bind(new IPEndPoint(any, 0));
            return udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    internal static void Wake(string address, ulong credential, bool ps5)
    {
        using var sender = new LocalWakeSender(address, credential, ps5);
        sender.Send();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        worker.GetAwaiter().GetResult();
        lifetime.Dispose();
    }
}