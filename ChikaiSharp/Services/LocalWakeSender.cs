using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ChikaiSharp.Services;

internal sealed class LocalWakeSender : IDisposable
{
    private readonly UdpClient udp;
    private readonly IPEndPoint endpoint;
    private readonly byte[] packet;

    internal LocalWakeSender(string address, ulong credential, bool ps5)
    {
        var family = ConsoleDiscovery.Family(address);
        var target = Dns.GetHostAddresses(address, family).First();
        endpoint = new IPEndPoint(target, ps5 ? 9302 : 987);
        var message = FormattableString.Invariant($"WAKEUP * HTTP/1.1\nclient-type:vr\nauth-type:R\nmodel:w\napp-type:r\nuser-credential:{credential}\ndevice-discovery-protocol-version:{(ps5 ? ConsoleDiscovery.Ps5Protocol : ConsoleDiscovery.Ps4Protocol)}\n\0");
        packet = Encoding.ASCII.GetBytes(message);
        udp = ConsoleDiscovery.OpenSocket(family);
    }

    internal void Send() => udp.Send(packet, endpoint);

    public void Dispose() => udp.Dispose();
}