namespace ChikaiSharp.Services;

// Counts are interleaved S16 samples. Both producers retain the newest audio on overflow.
internal sealed class AudioRingBuffer(int capacity)
{
    private readonly short[] data = new short[capacity];
    private int head;

    internal int Count
    {
        get; private set;
    }

    internal int Capacity => data.Length;

    internal void Skip(int n)
    {
        head = (head + n) % Capacity;
        Count -= n;
    }

    internal void Write(ReadOnlySpan<short> input)
    {
        if (input.Length > Capacity)
            input = input[^Capacity..];
        Skip(Math.Max(0, Count + input.Length - Capacity));
        int tail = (head + Count) % Capacity;
        int n = Math.Min(input.Length, Capacity - tail);
        input[..n].CopyTo(data.AsSpan(tail));
        input[n..].CopyTo(data);
        Count += input.Length;
    }

    internal void Read(Span<short> output)
    {
        int n = Math.Min(output.Length, Capacity - head);
        data.AsSpan(head, n).CopyTo(output);
        data.AsSpan(0, output.Length - n).CopyTo(output[n..]);
        Skip(output.Length);
    }
}
