using System.Numerics;
using System.Runtime.InteropServices;
using static ChikaiSharp.Services.WindowsAudio;

namespace ChikaiSharp.Services;

internal sealed class SpeechProcessor(int noiseDb, int echoDb)
{
    private const int Tail = 10 * Frame;
    private readonly float[] history = new float[Rate];
    private readonly float[] window = new float[Tail + Frame];
    private readonly float noiseFloor = Attenuation(noiseDb);
    private readonly float echoFloor = Attenuation(echoDb);
    private long begin;
    private long end;
    private float noisePower = 200 * 200;
    private float level = 1;

    private static float Attenuation(int db) => MathF.Pow(10, -Math.Clamp(db, 0, 60) / 20f);

    internal void Reference(ReadOnlySpan<short> pcm, int channels, long first)
    {
        lock (history)
        {
            if (first < begin || first > end + Frame)
                begin = end = first;
            for (long t = end; t < first; t++)
                history[t % Rate] = 0;
            end = first + pcm.Length / channels;
            for (int i = 0; i < pcm.Length; i += channels)
                history[first++ % Rate] = (pcm[i] + pcm[i + channels - 1]) * 0.5f;
            begin = Math.Max(begin, end - Rate);
        }
    }

    internal void Process(Span<short> pcm, long first)
    {
        Span<float> mic = stackalloc float[Frame];
        for (int i = 0; i < Frame; i++)
            mic[i] = (pcm[i * 2] + pcm[i * 2 + 1]) * 0.5f;
        if (echoFloor < 1)
            RemoveEcho(mic, first);

        // Track quiet frames quickly, but let the noise estimate rise slowly during speech.
        float power = Dot(mic, mic) / Frame;
        noisePower +=
            (Math.Min(power, noisePower * 2) - noisePower) * (power < noisePower ? .2f : .01f);
        noisePower = Math.Clamp(noisePower, 400, 1000 * 1000);
        float target = MathF.Sqrt(Math.Max(noiseFloor * noiseFloor, 1 - 1.5f * noisePower / (power + 1)));
        float step = (target - level) / Frame;
        for (int i = 0; i < Frame; i++)
        {
            level += step;
            pcm[2 * i] = pcm[2 * i + 1] = (short)
                Math.Clamp(mic[i] * level, short.MinValue, short.MaxValue);
        }
        level = target;
    }

    private void RemoveEcho(Span<float> mic, long first)
    {
        lock (history)
        {
            if (end <= first - Tail || begin >= first + Frame)
                return;
            for (int i = 0; i < window.Length; i++)
            {
                long t = first - Tail + i;
                window[i] = t >= begin && t < end ? history[t % Rate] : 0;
            }
        }

        // Fit the strongest delayed playback path. Reject weak matches during double talk.
        float energy = Dot(mic, mic);
        if (energy < Frame)
            return;
        double reference = Dot(window.AsSpan(0, Frame), window.AsSpan(0, Frame));
        double best = energy * .16;
        int position = -1;
        float scale = 0;
        for (int i = 0; i <= Tail; i++)
        {
            if (i != 0)
            {
                float add = window[i + Frame - 1],
                    remove = window[i - 1];
                reference += (double)add * add - (double)remove * remove;
            }
            if (reference < Frame)
                continue;
            double cross = Dot(mic, window.AsSpan(i, Frame));
            double explained = cross * cross / reference;
            if (explained <= best)
                continue;
            best = explained;
            position = i;
            scale = (float)Math.Clamp(cross / reference, -2, 2) * (1 - echoFloor);
        }
        if (position >= 0)
            for (int i = 0; i < Frame; i++)
                mic[i] -= scale * window[position + i];
    }

    private static float Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        var a = MemoryMarshal.Cast<float, Vector<float>>(x);
        var b = MemoryMarshal.Cast<float, Vector<float>>(y);
        var sum = Vector<float>.Zero;
        for (int i = 0; i < a.Length; i++)
            sum += a[i] * b[i];
        return Vector.Sum(sum);
    }
}
