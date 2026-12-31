using ChikaiSharp.Models;
using System.Diagnostics;

namespace ChikaiSharp.Services;

internal sealed class VideoBuffer
{
    internal sealed record Header(byte[] Data, uint Width, uint Height, WindowsCodec Codec);
    private readonly record struct Frame(byte[] Data, ushort Index, long Time, bool Intra);

    private const int Capacity = 24;
    private const int CatchUpMs = 100;
    private readonly Queue<Frame> frames = new(Capacity);
    private Header? header;
    private bool waiting;
    private bool catchingUp;
    private int generation;
    private int decoding;
    private long lastDisplay;
    private long lastInput;
    private long skipped;

    internal bool Flush { get; private set; }

    internal int Pending
    {
        get
        {
            lock (frames)
                return frames.Count;
        }
    }

    internal long Skipped => Interlocked.Read(ref skipped);

    internal bool Stalled
    {
        get
        {
            long time = Volatile.Read(ref lastDisplay);
            return time != 0 && Environment.TickCount64 - time >= 1000;
        }
    }

    internal bool Receiving => Environment.TickCount64 - Volatile.Read(ref lastInput) < 1000;

    internal void Configure(Header value)
    {
        lock (frames)
        {
            if (header != null)
                Reset();
            header = value;
            Monitor.Pulse(frames);
        }
    }

    internal void Reset()
    {
        lock (frames)
        {
            Interlocked.Add(ref skipped, frames.Count);
            frames.Clear();
            waiting = true;
            catchingUp = false;
            generation++;
        }
    }

    internal bool Push(ReadOnlySpan<byte> data, ushort index, bool intra, long now)
    {
        lock (frames)
        {
            Interlocked.CompareExchange(ref lastDisplay, now, 0);
            Volatile.Write(ref lastInput, now);
            if (frames.Count == Capacity)
            {
                // Only a contiguous suffix beginning with a recent random access point is reusable.
                int keep = 0;
                ushort previous = 0;
                foreach (var frame in frames)
                {
                    if (frame.Intra && now - frame.Time <= CatchUpMs)
                        keep = 1;
                    else if (keep != 0 && frame.Index == unchecked((ushort)(previous + 1)))
                        keep++;
                    else
                        keep = 0;
                    previous = frame.Index;
                }

                if (intra || keep == Capacity || index != unchecked((ushort)(previous + 1)))
                    keep = 0;

                Trace.WriteLine($"视频队列积压 {now - frames.Peek().Time} ms，保留 {keep} 帧。");
                Interlocked.Add(ref skipped, frames.Count - keep);
                while (frames.Count > keep)
                    frames.Dequeue();

                generation++;
                waiting = keep == 0;
            }

            if (waiting && !intra)
            {
                Interlocked.Increment(ref skipped);
                return false;
            }

            waiting = false;
            frames.Enqueue(new Frame(data.ToArray(), index, now, intra));
            Monitor.Pulse(frames);
            return true;
        }
    }

    internal void Wake()
    {
        lock (frames)
            Monitor.PulseAll(frames);
    }

    internal Header WaitHeader(CancellationToken token)
    {
        lock (frames)
        {
            while (frames.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                Monitor.Wait(frames);
            }
            return header ?? throw new InvalidOperationException("没有收到视频分辨率和参数头。");
        }
    }

    internal IEnumerable<ReadOnlyMemory<byte>> Samples(Header profile, CancellationToken token)
    {
        bool first = true;
        while (true)
        {
            Frame frame;
            lock (frames)
            {
                while (frames.Count == 0 && ReferenceEquals(header, profile))
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(frames);
                }

                if (!ReferenceEquals(header, profile))
                    yield break;

                frame = frames.Dequeue();
                Flush = !first && decoding != generation;
                decoding = generation;
            }

            if (first || Flush)
            {
                first = false;
                byte[] combined = [.. profile.Data, .. frame.Data];
                yield return combined;
            }
            else
                yield return frame.Data;
        }
    }

    internal bool SkipDisplay(long now)
    {
        lock (frames)
        {
            long age = frames.TryPeek(out var oldest) ? now - oldest.Time : 0;
            if (frames.Count <= 2 && age < CatchUpMs)
                catchingUp = false;
            else if (age >= CatchUpMs)
                catchingUp = true;

            if (decoding == generation && (!catchingUp || now - Volatile.Read(ref lastDisplay) >= CatchUpMs))
                return false;

            Interlocked.Increment(ref skipped);
            return true;
        }
    }

    internal void Displayed(long now) => Volatile.Write(ref lastDisplay, now);
}