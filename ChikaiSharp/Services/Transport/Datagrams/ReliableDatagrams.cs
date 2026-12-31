namespace ChikaiSharp.Services;

internal sealed class ReliableDatagrams
{
    private sealed class PendingPacket(uint sequence, byte[] data, long now)
    {
        internal readonly uint Sequence = sequence;
        internal readonly byte[] Data = data;
        internal long Due = now + 200;
        internal int Retries;
    }

    private readonly List<PendingPacket> pending = [];
    private uint? acknowledged;

    private static bool Covered(uint sequence, uint ack) => unchecked(ack - sequence) < 0x80000000u;

    internal void Track(uint sequence, ReadOnlySpan<byte> data, long now)
    {
        lock (pending)
        {
            // A fast peer can acknowledge a packet before the sending thread registers it.
            if (acknowledged is uint previous && Covered(sequence, previous))
                return;
            if (pending.Count >= 1024)
                throw new InvalidOperationException("可靠 UDP 发送窗口已满。");
            foreach (var item in pending)
                if (item.Sequence == sequence)
                    throw new InvalidOperationException("重复的可靠 UDP 序号。");
            pending.Add(new PendingPacket(sequence, data.ToArray(), now));
        }
    }

    internal int Ack(uint sequence, Span<uint> removed)
    {
        lock (pending)
        {
            if (removed.Length < pending.Count)
                throw new ArgumentException("确认缓冲区不足。");
            if (acknowledged is uint previous && !Covered(previous, sequence))
                return 0;
            acknowledged = sequence;
            int count = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                var item = pending[i];
                if (Covered(item.Sequence, sequence))
                    removed[count++] = item.Sequence;
                else if (count != 0)
                    pending[i - count] = item;
            }
            pending.RemoveRange(pending.Count - count, count);
            return count;
        }
    }

    internal int Resend(long now, Action<byte[]> send)
    {
        int delay = 100;
        lock (pending)
        {
            for (int i = 0; i < pending.Count; i++)
            {
                var item = pending[i];
                if (item.Due <= now)
                {
                    if (item.Retries >= 25)
                    {
                        System.Diagnostics.Trace.WriteLine("可靠 UDP 数据报已达到重传上限。");
                        pending.RemoveAt(i--);
                        continue;
                    }
                    send(item.Data);
                    item.Retries++;
                    item.Due = now + 200;
                }
                delay = (int)Math.Min(delay, item.Due - now);
            }
        }
        return delay;
    }
}
