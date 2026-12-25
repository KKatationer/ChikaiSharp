using System.Net;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal sealed class LocalDatagrams(string address) : IDisposable
{
    internal const int Timeout = -2;
    internal const int Canceled = -3;

    private DatagramChannel? probe;
    private DatagramChannel? media;
    private Socket? negotiated;

    internal void Attach(Socket socket)
    {
        if (
            negotiated != null
            || probe != null
            || media != null
            || !socket.Connected
            || socket.SocketType != SocketType.Dgram
        )
            throw new InvalidOperationException("远程媒体通道状态无效。");
        socket.ReceiveBufferSize = 2 * 1024 * 1024;
        negotiated = socket;
    }

    internal long Received => media?.Received ?? 0;
    internal long Sent => media?.Sent ?? 0;
    internal long Acknowledged => media?.Acknowledged ?? 0;
    internal CongestionStats Stats { get; } = new();
    internal AutoResetEvent Changed { get; } = new(false);
    internal ControllerFeedback? Feedback
    {
        get; set;
    }

    internal DatagramChannel Open(int port, bool dontFragment)
    {
        if (port is not (9296 or 9297))
            throw new ArgumentOutOfRangeException(nameof(port));
        ref var channel = ref (port == 9297 ? ref probe : ref media);
        if (channel != null)
            throw new InvalidOperationException("UDP 通道已经打开。");
        if (negotiated != null)
        {
            if (probe != null || media != null)
                throw new InvalidOperationException("远程探测与媒体不能同时读取同一套接字。");
            return channel = new DatagramChannel(negotiated);
        }
        return channel = new DatagramChannel(new IPEndPoint(IPAddress.Parse(address), port), dontFragment);
    }

    internal void Close(DatagramChannel channel)
    {
        channel.Dispose();
        if (probe == channel)
            probe = null;
        if (media == channel)
            media = null;
    }

    public void Dispose()
    {
        probe?.Dispose();
        media?.Dispose();
        negotiated?.Dispose();
        negotiated = null;
        probe = media = null;
        Changed.Dispose();
    }
}
