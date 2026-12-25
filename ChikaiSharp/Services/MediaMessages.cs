// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL

namespace ChikaiSharp.Services;

internal static class MediaMessages
{
    // TakionMessage: payload type = field 1. The small messages have no optional fields.
    internal static ReadOnlySpan<byte> Heartbeat => [8, 3];
    internal static ReadOnlySpan<byte> RequestIdr => [8, 25];
    internal static ReadOnlySpan<byte> Disconnect =>
        "\u0008\u0008\u0052\u0016\u000a\u0014Client Disconnecting"u8;

    internal static int Corrupt(Span<byte> output, ushort start, ushort end)
    {
        if (output.Length < 12)
            throw new ArgumentException("损坏帧消息缓冲区过小。");
        output[0] = 8;
        output[1] = 5;
        output[2] = 0x32;
        output[4] = 8;
        int cursor = 5 + Varint(output[5..], start);
        output[cursor++] = 16;
        cursor += Varint(output[cursor..], end);
        output[3] = (byte)(cursor - 4);
        return cursor;
    }

    private static int Varint(Span<byte> destination, uint value)
    {
        int i = 0;
        while (value >= 128)
        {
            destination[i++] = (byte)((value & 127) | 128);
            value >>= 7;
        }
        destination[i++] = (byte)value;
        return i;
    }
}
