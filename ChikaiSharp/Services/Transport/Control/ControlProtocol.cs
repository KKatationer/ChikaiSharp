using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Text;

namespace ChikaiSharp.Services;

internal static class ControlProtocol
{
    private static readonly Message[] Pad =
    [
        new(0x13, [0, 0x40, 0]),
        new(0x11, [0xa0, 0xab, 0x51, 0xbd, 0xd1, 0x7e, 0, 0, 0xff, 0xff, 0xff, 0xff, 0xff, 0, 0, 0]),
    ];

    private static readonly Message[] Keyboard =
    [
        new(0x0d, [0, 0, 0, 1, 0, 0, 5, 0xae, 0, 0, 0, 0, 0, 0, 0, 0]),
        new(0x20, [1]),
    ];

    private static readonly Message Mute = new(0x36, [0, 1, 1, 89]);
    private static readonly Message Unmute = new(0x36, [0, 1, 0, 89]);
    private static readonly Message Home = new(0x14, [0, 0xff, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    private static readonly Message Standby = new(0x50, []);
    private static readonly Message ConnectMic = new(0x30, [0, 0]);

    private static readonly Message[] Startup =
    [
        Mute,
        Mute,
        new(0x910, [0, 0, 0, 0]),
    ];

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
        if (lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries) is not ["HTTP/1.1" or "HTTP/1.0", "200", ..])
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
                if (!Convert.TryFromBase64Chars(value, server, out int written) || written != server.Length)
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

    internal static int Write(Command command, Features features, int index, Span<byte> destination, out int type, out int length)
    {
        type = 0;
        length = 0;
        if (index < 0 || (features & ~(Features.DualSense | Features.Keyboard)) != 0)
            throw new ArgumentOutOfRangeException(nameof(index));

        Message message;
        if (command == Command.Initialize)
        {
            int padCount = (features & Features.DualSense) != 0 ? Pad.Length : 0;
            int keyboardCount = (features & Features.Keyboard) != 0 ? Keyboard.Length : 0;
            int start = padCount + keyboardCount;
            if (index == start + Startup.Length)
                return 0;

            ArgumentOutOfRangeException.ThrowIfGreaterThan(index, start + Startup.Length);

            message = index < padCount ? Pad[index]
                : index < start ? Keyboard[index - padCount]
                : Startup[index - start];
        }
        else
        {
            if (index != 0 || features != Features.None)
                throw new ArgumentException("无效的控制命令参数。");

            message = command switch
            {
                Command.Home => Home,
                Command.Standby => Standby,
                Command.ConnectMic => ConnectMic,
                Command.MuteMic => Mute,
                Command.UnmuteMic => Unmute,
                _ => throw new ArgumentOutOfRangeException(nameof(command)),
            };
        }

        message.Payload.AsSpan().CopyTo(destination);
        type = message.Type;
        length = message.Payload.Length;
        return 1;
    }

    private readonly record struct Message(ushort Type, byte[] Payload);

    internal enum Command
    {
        Initialize,
        Home,
        Standby,
        ConnectMic,
        MuteMic,
        UnmuteMic,
    }

    [Flags]
    internal enum Features
    {
        None = 0,
        DualSense = 1,
        Keyboard = 2,
    }
}