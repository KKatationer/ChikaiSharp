using System.Diagnostics;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;
using static ChikaiSharp.Services.WindowsAudio;

namespace ChikaiSharp.Services;

internal sealed class AudioPlayback : IWaveProvider, IDisposable
{
    private readonly WindowsAudio owner;
    private readonly int channels;
    private readonly int block;
    private readonly AudioRingBuffer queue;
    private readonly IOpusDecoder decoder;
    private readonly IOpusDecoder shadow;
    private readonly short[] pcm;
    private readonly short[] scratch;
    private readonly short[] last = new short[2];
    private readonly int baseCapacity;
    private int period;
    private int remaining;
    private int capacity;
    private int stable;
    private bool ready;
    private bool ramp;

    public WaveFormat WaveFormat
    {
        get;
    }

    internal int BufferedBytes
    {
        get
        {
            lock (queue)
                return queue.Count * 2;
        }
    }

    internal int CapacityBytes => Volatile.Read(ref capacity) * 2;

    internal AudioPlayback(WindowsAudio owner, int channels, int rate)
    {
        this.owner = owner;
        this.channels = channels;
        WaveFormat = new WaveFormat(rate, 16, channels);
        block = rate / 100;
        period = block;
        baseCapacity = Math.Max(owner.bufferBytes * rate / (Rate * 4), 2 * block) * channels;
        capacity = baseCapacity;
        // Reserve at most 100 ms; only consume extra headroom after actual device starvation.
        queue = new AudioRingBuffer(Math.Min(10 * block * channels, 2 * baseCapacity));
        decoder = OpusCodecFactory.CreateDecoder(rate, channels);
        shadow = OpusCodecFactory.CreateDecoder(rate, channels);
        pcm = new short[12 * block * channels];
        scratch = new short[pcm.Length];
    }

    internal void Push(ReadOnlySpan<byte> packet)
    {
        long now = Stopwatch.GetTimestamp();
        if (owner.lastArrival != 0)
            owner.longestGap = Math.Max(owner.longestGap, now - owner.lastArrival);
        owner.lastArrival = now;
        int limit = packet.IsEmpty ? block : pcm.Length / channels;
        int frames = decoder.Decode(packet, pcm, limit, false);
        if (frames <= 0)
            throw new InvalidOperationException("Opus decode failed");
        int n = frames * channels;
        lock (queue)
        {
            // Concentus has no state snapshot. Only this second decoder advances on underrun.
            shadow.Decode(packet, scratch, limit, false);
            remaining = 0;
            ready |=
                queue.Count + n
                >= Math.Min(baseCapacity, Math.Max(4 * block, period + 2 * block) * channels);
            int excess = Math.Max(0, queue.Count + n - capacity);
            if (excess > 0)
            {
                Interlocked.Add(ref owner.discarded, excess / channels);
                queue.Skip(Math.Min(queue.Count, excess));
                ramp = true;
            }
            queue.Write(pcm.AsSpan(Math.Max(0, n - capacity), Math.Min(n, capacity)));
            if (packet.IsEmpty)
            {
                Interlocked.Add(ref owner.networkLost, frames);
                Interlocked.Add(ref owner.concealed, frames);
            }
            else
                Interlocked.Add(ref owner.decoded, frames);
        }
    }

    public int Read(Span<byte> buffer)
    {
        int count = buffer.Length - buffer.Length % WaveFormat.BlockAlign;
        if (count == 0)
            return 0;
        var samples = MemoryMarshal.Cast<byte, short>(buffer[..count]);
        lock (queue)
        {
            period = samples.Length / channels;
            int n = ready ? Math.Min(queue.Count, samples.Length) : 0;
            queue.Read(samples[..n]);
            if (ramp && n > 0)
            {
                int length = Math.Min(n / channels, block / 4);
                for (int i = 0; i < length * channels; i++)
                {
                    int weight = i / channels + 1;
                    samples[i] = (short)(
                        (samples[i] * weight + last[i % channels] * (length - weight)) / length
                    );
                }
            }
            ramp = n < samples.Length;
            if (ramp)
                Conceal(samples[n..]);
            else if (capacity > baseCapacity && (stable += period) >= 5 * WaveFormat.SampleRate)
            {
                stable = 0;
                capacity = Math.Max(queue.Count, Math.Max(baseCapacity, capacity - block * channels));
            }
            samples[^channels..].CopyTo(last);
        }
        float volume = owner.gain;
        int audible = 0;
        for (int i = 0; i < samples.Length; i += channels)
        {
            int bits = 0;
            for (int j = i; j < i + channels; j++)
            {
                samples[j] = (short)(samples[j] * volume);
                bits |= (ushort)samples[j];
            }
            if (bits != 0)
                audible++;
        }
        if (WaveFormat.SampleRate == Rate)
            owner.processor?.Reference(samples, channels, Now + period);
        Interlocked.Add(ref owner.nonSilent, audible);
        Interlocked.Add(ref owner.submitted, period);
        return count;
    }

    private void Conceal(Span<short> missing)
    {
        if (!ready)
        {
            missing.Clear();
            return;
        }
        stable = 0;
        capacity = Math.Min(queue.Capacity, capacity + Math.Max(block * channels, missing.Length));
        while (!missing.IsEmpty)
        {
            if (remaining == 0)
            {
                if (shadow.Decode(ReadOnlySpan<byte>.Empty, scratch, block, false) != block)
                {
                    missing.Clear();
                    return;
                }
                remaining = block * channels;
            }
            int n = Math.Min(remaining, missing.Length);
            scratch.AsSpan(block * channels - remaining, n).CopyTo(missing);
            remaining -= n;
            missing = missing[n..];
            Interlocked.Add(ref owner.concealed, n / channels);
        }
    }

    public void Dispose()
    {
        decoder.Dispose();
        shadow.Dispose();
    }
}