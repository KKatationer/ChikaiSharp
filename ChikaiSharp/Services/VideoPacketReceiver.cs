// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;

namespace ChikaiSharp.Services;

// One receiver per serialized video stream. The frame is valid until the next Push.
internal sealed class VideoPacketReceiver
{
    internal enum Result
    {
        Ignored,
        Pending,
        Ready,
        Failed,
    }

    private const int Padding = 64;
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly int[] lengths = new int[512];
    private int current = -1;
    private int profile;
    private int slots;
    private int sources;
    private int size;
    private int stride;
    private int received;
    private bool finished;

    internal byte[] Buffer { get; private set; } = [];
    internal int FrameLength
    {
        get; private set;
    }
    internal int Frames
    {
        get; private set;
    }
    internal int Restored
    {
        get; private set;
    }
    internal int Failures
    {
        get; private set;
    }
    internal int Duplicates
    {
        get; private set;
    }
    internal int Late
    {
        get; private set;
    }
    internal int Invalid
    {
        get; private set;
    }
    internal int Packets
    {
        get; private set;
    }

    internal Result Push(ushort frame, int stream, int index, int total, int fec, ReadOnlySpan<byte> data, out int previousReceived, out int previousLost)
    {
        previousReceived = previousLost = 0;
        if (
            total < 1
            || total > lengths.Length
            || fec < 0
            || fec >= total
            || (uint)index >= (uint)total
            || data.Length is < 2 or > 65535
        )
            return Reject();

        int distance = unchecked((ushort)(frame - current));
        if (current >= 0 && distance >= 0x8000)
        {
            Late++;
            return Result.Ignored;
        }

        int unitSize = data.Length;
        if (index < total - fec)
            unitSize += BinaryPrimitives.ReadUInt16BigEndian(data);
        int unitStride = (unitSize + 15) & ~15;
        if (unitSize > 65535 || unitStride * total > MaxBytes)
            return Reject();

        if (current < 0 || distance != 0)
        {
            if (current >= 0)
            {
                previousReceived = received;
                previousLost = slots - received;
                if (!finished)
                    Failures++;
            }
            current = frame;
            profile = stream;
            slots = total;
            sources = total - fec;
            size = unitSize;
            stride = unitStride;
            received = FrameLength = 0;
            finished = false;
            Array.Clear(lengths, 0, slots);
            int required = stride * slots + Padding;
            if (Buffer.Length < required)
                Buffer = new byte[required];
        }
        else if (profile != stream || total != slots || sources != total - fec || unitSize != size)
            return Reject();

        if (lengths[index] != 0)
        {
            Duplicates++;
            return Result.Ignored;
        }
        lengths[index] = data.Length;
        received++;
        Packets++;
        // Late parity still counts for transport statistics but must not overwrite a delivered frame.
        if (finished)
            return Result.Ignored;
        data.CopyTo(Buffer.AsSpan(index * stride));
        if (received < sources)
            return Result.Pending;

        finished = true;
        FrameLength = VideoFrameAssembler.Assemble(Buffer, lengths.AsSpan(0, slots), sources, size, stride, out int restored);
        if (FrameLength == 0)
        {
            Failures++;
            return Result.Failed;
        }
        Buffer.AsSpan(FrameLength, Padding).Clear();
        Restored += restored;
        Frames++;
        return Result.Ready;
    }

    private Result Reject()
    {
        Invalid++;
        return Result.Ignored;
    }
}
