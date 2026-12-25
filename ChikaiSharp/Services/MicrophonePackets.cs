// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;

namespace ChikaiSharp.Services;

internal sealed class MicrophonePackets(bool ps5, Func<byte[], int, int> send)
{
    private readonly byte[] packet = new byte[ps5 ? 140 : 139];
    private readonly byte[] history = new byte[80];
    private ushort index;
    private bool primed;

    internal void ClearHistory()
    {
        Array.Clear(history);
        Array.Clear(packet);
        primed = false;
    }

    internal int Push(byte[] opus, int length)
    {
        if (length != 40 || opus.Length < length)
            throw new ArgumentException("麦克风帧必须为 40 字节。");
        var current = opus.AsSpan(0, length);
        if (!primed)
        {
            current.CopyTo(history);
            current.CopyTo(history.AsSpan(40));
            primed = true;
        }
        // The transport protects the whole packet in place. Never reuse its payload as history.
        var header = packet.AsSpan(0, packet.Length - 120);
        header.Clear();
        header[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(header[1..], index);
        index = unchecked((ushort)(index + 1));
        BinaryPrimitives.WriteUInt16BigEndian(header[3..], index);
        BinaryPrimitives.WriteUInt32BigEndian(header[5..], 0x00022821);
        header[9] = 5;
        var payload = packet.AsSpan(header.Length);
        current.CopyTo(payload);
        history.CopyTo(payload[40..]);
        history.AsSpan(40).CopyTo(history);
        current.CopyTo(history.AsSpan(40));
        return send(packet, packet.Length);
    }
}
