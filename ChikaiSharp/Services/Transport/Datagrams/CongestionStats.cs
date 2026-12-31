namespace ChikaiSharp.Services;

internal sealed class CongestionStats
{
    internal readonly record struct Report(ushort Received, ushort Lost, double ActualLoss);

    private readonly object gate = new object();
    private readonly HashSet<ushort> audio = [];
    private int audioBase = -1;
    private int audioSpan;
    private long received;
    private long lost;
    private double lastLoss;
    private int reports;

    internal double LastLoss => Volatile.Read(ref lastLoss);
    internal int Reports => Volatile.Read(ref reports);

    internal void Video(int count, int missing)
    {
        if (count is < 0 or > 512 || missing < 0 || missing > 512 - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            received += count;
            lost += missing;
        }
    }

    internal void Audio(ushort first, int units)
    {
        if (units is < 1 or > 15)
            throw new ArgumentOutOfRangeException(nameof(units));
        lock (gate)
        {
            if (audioBase < 0)
                audioBase = first;
            for (int i = 0; i < units; i++)
            {
                ushort sequence = unchecked((ushort)(first + i));
                int offset = unchecked((ushort)(sequence - audioBase));
                // Older intervals have already been reported; do not count their late arrivals twice.
                if (offset >= 0x8000)
                    continue;
                audio.Add(sequence);
                audioSpan = Math.Max(audioSpan, offset + 1);
            }
        }
    }

    internal Report Complete(double maximum)
    {
        if (!double.IsFinite(maximum) || maximum is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        lock (gate)
        {
            long total = received + lost + audioSpan;
            long missing = lost + audioSpan - audio.Count;
            double actual = total == 0 ? 0 : (double)missing / total;
            if (audioSpan > 0)
                audioBase = unchecked((ushort)(audioBase + audioSpan));
            audio.Clear();
            audioSpan = 0;
            received = lost = 0;
            Volatile.Write(ref lastLoss, actual);
            Interlocked.Increment(ref reports);

            // Keep the ratio representable rather than wrapping the two 16-bit wire counters.
            int wireTotal = (int)Math.Min(total, ushort.MaxValue);
            int wireLost =
                total <= ushort.MaxValue && actual <= maximum
                    ? (int)missing
                    : (int)(wireTotal * Math.Min(actual, maximum));
            return new Report((ushort)(wireTotal - wireLost), (ushort)wireLost, actual);
        }
    }
}
