
namespace ChikaiSharp.Services;

internal sealed class PendingRudpPacket(ushort ack, byte[] bytes)
{
    internal readonly ushort Ack = ack;
    internal readonly byte[] Bytes = bytes;
    internal long Sent = Environment.TickCount64;
    internal int Tries;
}
