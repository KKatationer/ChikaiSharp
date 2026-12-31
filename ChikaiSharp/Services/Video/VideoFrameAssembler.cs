using System.Buffers.Binary;

namespace ChikaiSharp.Services;

internal static class VideoFrameAssembler
{
    internal static int Assemble(Span<byte> buffer, ReadOnlySpan<int> lengths, int sources, int size, int stride, out int restored)
    {
        restored = 0;
        if (sources <= 0 || sources > lengths.Length || lengths.Length > 512 || size < 2 || stride < size || stride > buffer.Length / lengths.Length)
            return 0;

        int missing = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            int length = lengths[i];
            if (length == 0)
            {
                if (i < sources)
                    missing++;
                continue;
            }
            if (length < 2 || length > size || (i >= sources && length != size))
                return 0;
        }

        if (missing > 0 && (lengths.Length > 256 || missing > lengths.Length - sources || !Recover(buffer, lengths, sources, size, stride, missing)))
            return 0;

        int written = 0;
        for (int i = 0; i < sources; i++)
        {
            var slot = buffer.Slice(i * stride, size);
            int length = lengths[i];
            if (length == 0)
            {
                length = size - BinaryPrimitives.ReadUInt16BigEndian(slot);
                if (length < 2)
                    return 0;
            }
            slot[2..length].CopyTo(buffer[written..]);
            written += length - 2;
        }
        restored = missing;
        return written;
    }

    private static bool Recover(Span<byte> buffer, ReadOnlySpan<int> lengths, int sources, int size, int stride, int count)
    {
        Span<int> missing = stackalloc int[count];
        Span<int> rows = stackalloc int[count];

        int found = 0;
        for (int i = sources; i < lengths.Length && found < count; i++)
            if (lengths[i] != 0)
                rows[found++] = i;

        if (found != count)
            return false;

        found = 0;
        for (int i = 0; i < sources; i++)
        {
            if (lengths[i] == 0)
                missing[found++] = i;
            else
                buffer.Slice(i * stride + lengths[i], size - lengths[i]).Clear();
        }

        int parity = lengths.Length - sources;
        Span<byte> matrix = stackalloc byte[count * count]; // count <= 128
        for (int r = 0; r < count; r++)
        {
            var rhs = buffer.Slice(rows[r] * stride, size);
            int row = rows[r] - sources;
            for (int i = 0; i < sources; i++)
                if (lengths[i] != 0)
                    AddScaled(rhs, buffer.Slice(i * stride, size), GaloisField.Inverse[row ^ (parity + i)]);

            for (int c = 0; c < count; c++)
                matrix[r * count + c] = GaloisField.Inverse[row ^ (parity + missing[c])];
        }

        // Every square minor of a Cauchy matrix is nonsingular, including leading minors.
        for (int c = 0; c < count; c++)
        {
            var pivot = matrix.Slice(c * count, count);
            if (pivot[c] == 0)
                return false;

            var rhs = buffer.Slice(rows[c] * stride, size);
            int scale = GaloisField.Inverse[pivot[c]] << 8;
            for (int j = c; j < count; j++)
                pivot[j] = GaloisField.Product[scale + pivot[j]];

            for (int j = 0; j < size; j++)
                rhs[j] = GaloisField.Product[scale + rhs[j]];

            for (int r = 0; r < count; r++)
            {
                if (r == c)
                    continue;

                var row = matrix.Slice(r * count, count);
                byte factor = row[c];
                AddScaled(row[c..], pivot[c..], factor);
                AddScaled(buffer.Slice(rows[r] * stride, size), rhs, factor);
            }
        }

        for (int i = 0; i < count; i++)
            buffer.Slice(rows[i] * stride, size).CopyTo(buffer[(missing[i] * stride)..]);

        return true;
    }

    private static void AddScaled(Span<byte> dest, ReadOnlySpan<byte> source, byte factor)
    {
        int offset = factor << 8;
        for (int i = 0; i < source.Length; i++)
            dest[i] ^= GaloisField.Product[offset + source[i]];
    }

    private static class GaloisField
    {
        internal static readonly byte[] Product = new byte[256 * 256];
        internal static readonly byte[] Inverse = new byte[256];

        static GaloisField()
        {
            for (int a = 1; a < 256; a++)
            {
                int offset = a << 8;
                for (int b = 1; b < 256; b++)
                {
                    int value = Product[offset + (b >> 1)] << 1;
                    if (value >= 256)
                        value ^= 0x11d;

                    if ((b & 1) != 0)
                        value ^= a;

                    Product[offset + b] = (byte)value;

                    if (value == 1)
                        Inverse[a] = (byte)b;
                }
            }
        }
    }
}