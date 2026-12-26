// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class HapticLayout
{
    private const int Side = 16;
    private const int Block = Side * 2;
    private const int Frame = 60;
    private const int PauseMs = 100;

    private readonly short[] pending = new short[Block];
    private readonly short[] stereo = new short[Block];
    private readonly short[] output = new short[Frame];
    private int received;
    private int next = -1;
    private long last;

    private void Interleave()
    {
        for (int channel = 0; channel < 2; channel++)
        {
            var run = pending.AsSpan(channel * Side, Side);
            // A missing part of a block must not turn an impulse into a sustained effect.
            bool hold = received == Block && run[0] != 0 && !run[1..].ContainsAnyExcept((short)0);
            for (int i = 0; i < Side; i++)
                stereo[2 * i + channel] = hold ? run[0] : run[i];
        }
        received = 0;
    }

    internal void Reset()
    {
        next = -1;
        received = 0;
        Array.Clear(pending);
        Array.Clear(stereo);
    }

    internal ReadOnlySpan<byte> Decode(ushort frame, ReadOnlySpan<byte> data, long now)
    {
        if (data.Length != Frame * sizeof(short))
        {
            Reset();
            return data;
        }
        if (frame != next || now - last > PauseMs)
            Reset();
        next = unchecked((ushort)(frame + 1));
        last = now;

        // Frame 1 starts at the left run. Play the previous block while assembling this one.
        int slot = unchecked((ushort)(frame - 1)) * Frame % Block;
        var input = MemoryMarshal.Cast<byte, short>(data);
        int offset = 0;
        while (offset < Frame)
        {
            int length = Math.Min(Block - slot, Frame - offset);
            stereo.AsSpan(slot, length).CopyTo(output.AsSpan(offset));
            input.Slice(offset, length).CopyTo(pending.AsSpan(slot));
            received += length;
            offset += length;
            slot += length;
            if (slot == Block)
            {
                Interleave();
                slot = 0;
            }
        }
        return MemoryMarshal.AsBytes(output.AsSpan());
    }
}
