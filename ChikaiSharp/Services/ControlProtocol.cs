using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Text;

namespace ChikaiSharp.Services;

internal static class ControlProtocol
{
    internal static byte[] Request(IPAddress address, int port, int target, ReadOnlySpan<byte> fields)
    {
        var (path, version, length) = target switch
        {
            800 => ("/sce/rp/session/ctrl", "8.0", 58),
            900 => ("/sce/rp/session/ctrl", "9.0", 58),
            1000 => ("/sie/ps4/rp/sess/ctrl", "10.0", 62),
            1000100 => ("/sie/ps5/rp/sess/ctrl", "1.0", 66),
            _ => throw new InvalidDataException("不支持的控制协议版本。"),
        };
        if (fields.Length != length)
            throw new InvalidDataException("控制握手字段长度无效。");
        // Encrypted fields arrive in protocol counter order: auth, device, OS, bitrate, stream type.
        var text = new StringBuilder(512);
        text.Append($"GET {path} HTTP/1.1\r\nHost: {address}:{port}\r\n")
            .Append("User-Agent: remoteplay Windows\r\nConnection: keep-alive\r\nContent-Length: 0\r\n")
            .Append($"RP-Auth: {Convert.ToBase64String(fields[..16])}\r\nRP-Version: {version}\r\n")
            .Append($"RP-Did: {Convert.ToBase64String(fields[16..48])}\r\n")
            .Append("RP-ControllerType: 3\r\nRP-ClientType: 11\r\n")
            .Append($"RP-OSType: {Convert.ToBase64String(fields[48..58])}\r\nRP-ConPath: 1\r\n");
        if (target == 1000100)
            text.Append("RP-PadProcNo: 3\r\n");
        if (target >= 1000)
            text.Append($"RP-StartBitrate: {Convert.ToBase64String(fields[58..62])}\r\n");
        if (target == 1000100)
            text.Append($"RP-StreamingType: {Convert.ToBase64String(fields[62..])}\r\n");
        return Encoding.ASCII.GetBytes(text.Append("\r\n").ToString());
    }

    internal static (byte[]? ServerType, bool Prohibit) ParseResponse(ReadOnlySpan<byte> header)
    {
        if (!header.EndsWith("\r\n\r\n"u8))
            throw new InvalidDataException("控制应答不完整。");
        var lines = Encoding.ASCII.GetString(header[..^4]).Split("\r\n");
        if (
            lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            is not ["HTTP/1.1" or "HTTP/1.0", "200", ..]
        )
            throw new InvalidDataException("主机拒绝了控制连接。");
        byte[]? server = null;
        bool? prohibit = null;
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
                throw new InvalidDataException("控制应答字段无效。");
            var name = line.AsSpan(0, colon);
            var value = line.AsSpan(colon + 1).Trim();
            if (name.Equals("RP-Server-Type", StringComparison.OrdinalIgnoreCase))
            {
                if (server != null)
                    throw new InvalidDataException("重复的主机类型字段。");
                server = new byte[16];
                if (
                    !Convert.TryFromBase64Chars(value, server, out int written)
                    || written != server.Length
                )
                    throw new InvalidDataException("主机类型字段长度无效。");
            }
            else if (name.Equals("RP-Prohibit", StringComparison.OrdinalIgnoreCase))
            {
                if (prohibit != null || value is not ("0" or "1"))
                    throw new InvalidDataException("串流显示限制字段无效。");
                prohibit = value is "1";
            }
        }
        return (server, prohibit ?? false);
    }

    // Zero means partial input. An empty payload is still an eight-byte message.
    internal static int FrameSize(ReadOnlySpan<byte> data, out int type)
    {
        type = 0;
        if (data.Length < 8)
            return 0;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (size > 504)
            throw new InvalidDataException("控制消息超过接收缓冲区。");
        if (data.Length < 8 + size)
            return 0;
        type = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        return 8 + (int)size;
    }
}
