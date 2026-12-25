namespace ChikaiSharp.Services;

internal sealed class ReliableDatagram(uint sequence, byte[] data, long now)
{
    internal readonly uint Sequence = sequence;
    internal readonly byte[] Data = data;
    internal long Due = now + 200;
    internal int Retries;
}
