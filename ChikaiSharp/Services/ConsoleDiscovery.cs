using System.Net;
using System.Net.Sockets;
using System.Text;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal sealed class ConsoleDiscovery : IDisposable
{
    private const string Ps4Protocol = "00020020";
    private const string Ps5Protocol = "00030010";
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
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

    private static AddressFamily Family(string? address) =>
        address?.Contains(':') == true ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

    private static UdpClient OpenSocket(AddressFamily family)
    {
        var udp = new UdpClient(family);
        try
        {
            if (family == AddressFamily.InterNetwork)
                udp.EnableBroadcast = true;
            IPAddress any =
                family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
            for (int port = 9303; port <= 9320; port++)
            {
                try
                {
                    udp.Client.Bind(new IPEndPoint(any, port == 9320 ? 0 : port));
                    return udp;
                }
                catch (SocketException ex)
                    when (port < 9320
                        && ex.SocketErrorCode
                            is SocketError.AddressAlreadyInUse
                                or SocketError.AccessDenied
                    )
                {
                }
            }
            throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    private static async Task WatchAsync(UdpClient udp, string? address, Action<List<FoundHost>> changed, CancellationToken cancel)
    {
        int interval = address == null ? 2500 : 1000;
        var hosts = new Dictionary<string, (FoundHost Host, int Round)>();
        IPAddress? target = address == null ? IPAddress.Broadcast : null;
        for (int round = 0; ; round++)
        {
            cancel.ThrowIfCancellationRequested();
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            tick.CancelAfter(interval);
            var expired = hosts.Where(pair => round - pair.Value.Round > 3).ToArray();
            foreach (var pair in expired)
                hosts.Remove(pair.Key);
            if (expired.Length > 0)
                changed(hosts.Values.Select(value => value.Host).ToList());
            try
            {
                if (target == null)
                {
                    var addresses = await Dns.GetHostAddressesAsync(address!, Family(address), tick.Token);
                    target = addresses.FirstOrDefault()
                        ?? throw new SocketException((int)SocketError.HostNotFound);
                }
                foreach (bool ps5 in new[] { false, true })
                {
                    string protocol = ps5 ? Ps5Protocol : Ps4Protocol;
                    var message = Encoding.ASCII.GetBytes($"SRCH * HTTP/1.1\ndevice-discovery-protocol-version:{protocol}\n\0");
                    await udp.SendAsync(message, new IPEndPoint(target, ps5 ? 9302 : 987), tick.Token);
                }
                while (!tick.IsCancellationRequested)
                {
                    UdpReceiveResult reply;
                    try
                    {
                        reply = await udp.ReceiveAsync(tick.Token);
                    }
                    catch (SocketException ex)
                        when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        continue;
                    }
                    var host = Parse(reply);
                    if (host == null)
                        continue;
                    bool known = hosts.TryGetValue(host.Mac, out var previous);
                    if (!known && hosts.Count >= 32)
                        continue;
                    hosts[host.Mac] = (host, round);
                    if (!known || previous.Host != host)
                        changed(hosts.Values.Select(value => value.Host).ToList());
                }
            }
            catch (OperationCanceledException) when (tick.IsCancellationRequested) { }
            catch (SocketException)
            {
                await Task.Delay(interval, cancel);
            }
        }
    }

    private static FoundHost? Parse(UdpReceiveResult reply)
    {
        string[] lines = Encoding.UTF8.GetString(reply.Buffer).TrimEnd('\0').Split('\n');
        string[] status = lines[0].TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (
            status.Length < 2
            || !status[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
            || !int.TryParse(status[1], out int code)
        )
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
        return new FoundHost(reply.RemoteEndPoint.Address.ToString(), headers.GetValueOrDefault("host-name", ""), mac.ToUpperInvariant(), headers.GetValueOrDefault("device-discovery-protocol-version") == Ps5Protocol, code switch
        {
            200 => HostPower.Ready,
            620 => HostPower.Standby,
            _ => HostPower.Unknown,
        }, headers.GetValueOrDefault("running-app-name", ""))
        {
            TitleId = headers.GetValueOrDefault("running-app-titleid", ""),
        };
    }

    internal static void Wake(string address, ulong credential, bool ps5)
    {
        var family = Family(address);
        var target = Dns.GetHostAddresses(address, family).First();
        using var udp = OpenSocket(family);
        string message = FormattableString.Invariant($"WAKEUP * HTTP/1.1\nclient-type:vr\nauth-type:R\nmodel:w\napp-type:r\nuser-credential:{credential}\ndevice-discovery-protocol-version:{(ps5 ? Ps5Protocol : Ps4Protocol)}\n\0");
        udp.Send(Encoding.ASCII.GetBytes(message), new IPEndPoint(target, ps5 ? 9302 : 987));
    }

    public void Dispose()
    {
        lifetime.Cancel();
        worker.GetAwaiter().GetResult();
        lifetime.Dispose();
    }
}
