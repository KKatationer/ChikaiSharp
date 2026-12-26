// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
namespace ChikaiSharp.Services;

internal sealed class AudioUnits(bool haptics, Action<ReadOnlySpan<byte>> deliver)
{
    private const int Lookahead = 3;
    private readonly byte[][] slots = [new byte[255], new byte[255], new byte[255], new byte[255]];
    private readonly int[] sizes = new int[4];
    private readonly HapticLayout? layoutDecoder = haptics ? new HapticLayout() : null;
    private ushort next;
    private bool started;
    private bool wrapped;

    internal void Reset()
    {
        Array.Clear(sizes);
        layoutDecoder?.Reset();
        started = wrapped = false;
    }

    internal void Receive(ReadOnlySpan<byte> data, int layout)
    {
        ushort first = unchecked((ushort)(layout >> 16));
        int sources = layout & 15,
            copies = (layout >> 4) & 15,
            size = (layout >> 8) & 255;
        if (size == 0 || data.IsEmpty || data.Length != (sources + copies) * size)
            throw new ArgumentException("音频分片长度无效。");
        if (first > 32768)
            wrapped = true;
        // Redundant copies follow the new units on the wire. Recover a gap before advancing the window.
        for (int i = -copies; i < sources; i++)
        {
            if (i < 0 && (!started || (!wrapped && first + i < 1)))
                continue;
            int offset = i < 0 ? sources + copies + i : i;
            var unit = data.Slice(offset * size, size);
            ushort id = unchecked((ushort)(first + i));
            int ahead = started ? unchecked((short)(id - next)) : 0;
            if (ahead < 0)
                continue;
            if (!started || ahead > 32)
            {
                Array.Clear(sizes);
                started = true;
                next = id;
                ahead = 0;
            }
            if (layoutDecoder != null)
            {
                next = unchecked((ushort)(id + 1));
                deliver(layoutDecoder.Decode(id, unit, Environment.TickCount64));
                continue;
            }
            while (ahead >= Lookahead)
            {
                int index = next & 3;
                int length = sizes[index];
                sizes[index] = 0;
                next = unchecked((ushort)(next + 1));
                ahead--;
                // An empty unit invokes Opus packet loss concealment.
                deliver(slots[index].AsSpan(0, length));
            }
            unit.CopyTo(slots[id & 3]);
            sizes[id & 3] = size;
        }
    }
}
