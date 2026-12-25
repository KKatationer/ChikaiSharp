using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal static class LocalRegistration
{
    private const int Ps5 = 1000100;
    private const int Ps4 = 1000;
    private const int Ps4Account = 900;
    private const int Ps4Online = 800;
    private const int Port = 9295;
    private const int Limit = 8192;

    internal static async Task<IPEndPoint> DiscoverAsync(IPEndPoint endpoint, bool broadcast, bool ps5, CancellationToken token)
    {
        using var udp = new UdpClient(endpoint.AddressFamily);
        byte[] probe = Encoding.ASCII.GetBytes(ps5 ? "SRC3\0" : "SRC2\0");
        if (broadcast)
        {
            udp.EnableBroadcast = true;
            await udp.SendAsync(probe, endpoint, token).ConfigureAwait(false);
        }
        else
        {
            udp.Connect(endpoint);
            await udp.SendAsync(probe, token).ConfigureAwait(false);
        }

        byte[] expected = Encoding.ASCII.GetBytes(ps5 ? "RES3" : "RES2");
        while (true)
        {
            var reply = await udp.ReceiveAsync(token).ConfigureAwait(false);
            if (reply.RemoteEndPoint.Port == Port && reply.Buffer.AsSpan().StartsWith(expected))
                return reply.RemoteEndPoint;
        }
    }

    internal static async Task<RegistrationData> RegisterAsync(string address, int target, byte[] account, string? online, uint pin, uint consolePin, CancellationToken cancel)
    {
        if (
            target is not (Ps5 or Ps4 or Ps4Account or Ps4Online)
            || account.Length != 8
            || pin > 99999999
        )
            throw new ArgumentException("不支持的配对参数。");
        if (
            target == Ps4Online
            && (
                string.IsNullOrWhiteSpace(online)
                || online.Length > 16
                || online.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            )
        )
            throw new ArgumentException("请输入有效的 PSN Online ID。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(3000);
        var token = timeout.Token;
        bool broadcast = address == "255.255.255.255";
        IPAddress ip = IPAddress.Broadcast;
        if (!broadcast)
        {
            var addresses = await Dns.GetHostAddressesAsync(address, token).ConfigureAwait(false);
            ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new IOException("找不到主机地址。");
        }
        var endpoint = await DiscoverAsync(new IPEndPoint(ip, Port), broadcast, target == Ps5, token)
            .ConfigureAwait(false);

        timeout.CancelAfter(3000);
        await Task.Delay(100, token).ConfigureAwait(false);
        using var client = new TcpClient(ip.AddressFamily);
        await client.ConnectAsync(endpoint, token).ConfigureAwait(false);
        using var stream = client.GetStream();
        using var aes = Aes.Create();
        byte[] request = Request(target, account, online, pin, RandomNumberGenerator.GetBytes(16), aes);
        await stream.WriteAsync(request, token).ConfigureAwait(false);
        timeout.CancelAfter(3000);
        return await Response(stream, aes, target, consolePin, token).ConfigureAwait(false);
    }

    internal static async Task<RegistrationData> Response(Stream stream, Aes aes, int target, uint consolePin, CancellationToken token)
    {
        byte[] encrypted = await ReadResponse(stream, token).ConfigureAwait(false);
        byte[] clear = Transform(aes, encrypted, false);
        try
        {
            token.ThrowIfCancellationRequested();
            return Parse(clear, target, consolePin);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    // regist.c uses a fixed 'A' prefix: columns 1 and 8 of the rpcrypt.c registration tables.

    internal static byte[] Request(int target, byte[] account, string? online, uint pin, byte[] nonce, Aes aes, PsnRegistrationContext? psn = null)
    {
        bool legacy = target is Ps4Account or Ps4Online;
        var (baseKey, maskHex, seed) = target switch
        {
            Ps5 => (
                "d860e146bdb0bd94b460070bb14fe723",
                "a83761b527fc076e62433aa701958a85",
                "464687b349ca8ce859c5270f5d7a69d6"
            ),
            Ps4 => (
                "cebcb640080776047b85e85bf3ec9463",
                "5febfef891b04246a625a87a6bcc4958",
                "20d66f5904ea7c14e557ffc52e488ac8"
            ),
            Ps4Account or Ps4Online => (
                "3f1cc4b6dcbb3ecc50baedef9734c7c9",
                "e1ec9c3addbd0885fc0e1d789032c004",
                "ac078883c83a1fe811463af39ee3e377"
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        byte[] key = Convert.FromHexString(baseKey);
        byte[] mask = Convert.FromHexString(maskHex);
        byte[] ivSeed = Convert.FromHexString(seed);
        if (psn != null)
        {
            if (
                legacy
                || account.Length != 8
                || psn.Data1.Length != 16
                || psn.Data2.Length != 16
                || psn.Custom.Length != 16
                || nonce.Length != 16
            )
                throw new ArgumentException("PSN 注册参数无效。");
            aes.Key = psn.Data1;
            byte[] customIvInput = [.. psn.Data2, .. new byte[8]];
            aes.IV = HMACSHA256.HashData(ivSeed, customIvInput)[..16];
            byte[] encrypted = Transform(aes, psn.Custom, true);
            for (int i = 0; i < key.Length; i++)
                key[i] ^= encrypted[i];
            CryptographicOperations.ZeroMemory(encrypted);
        }
        else
        {
            var pinBlock = key.AsSpan(legacy ? 0 : 12, 4);
            BinaryPrimitives.WriteUInt32BigEndian(pinBlock, BinaryPrimitives.ReadUInt32BigEndian(pinBlock) ^ pin);
        }
        aes.Key = key;
        CryptographicOperations.ZeroMemory(key);
        // Both directions start with counter 0.
        byte[] ivInput = new byte[24];
        nonce.CopyTo(ivInput, 0);
        aes.IV = HMACSHA256.HashData(ivSeed, ivInput)[..16];
        byte[] prefix = new byte[0x1e0];
        prefix.AsSpan().Fill((byte)'A');
        for (int i = 0; i < 16; i++)
        {
            if (legacy)
            {
                prefix[0x11c + i] = unchecked((byte)((nonce[i] - i - 0x29) ^ mask[i]));
                continue;
            }
            int offset = i < 8 ? 0x191 + i : 0xc7 + i - 8;
            prefix[offset] =
                psn != null
                    ? unchecked((byte)((nonce[i] - i + (target == Ps5 ? 0x2b : -0x29)) ^ mask[i]))
                    : unchecked((byte)((nonce[i] ^ mask[i]) + (target == Ps5 ? -0x2d : 0x29) + i));
        }

        string client = legacy
            ? "Windows"
            : "dabfa2ec873de5839bee8d3f4c0239c4282c07c25c6077a2931afcf0adc0d34f";
        string identity =
            target == Ps4Online
                ? $"Np-Online-Id: {online}"
                : $"Np-AccountId: {Convert.ToBase64String(account)}";
        byte[] inner = Encoding.ASCII.GetBytes($"Client-Type: {client}\r\n{identity}\r\n");
        string path =
            legacy ? "/sce/rp/regist"
            : target == Ps5 ? "/sie/ps5/rp/sess/rgst"
            : "/sie/ps4/rp/sess/rgst";
        string version = target switch
        {
            Ps5 => "RP-Version: 1.0\r\n",
            Ps4 => "RP-Version: 10.0\r\n",
            Ps4Account => "RP-Version: 9.0\r\n",
            _ => "",
        };
        // PSN sends the hole-punch client's local address instead of the LAN placeholder.
        string host = psn?.Local.ToString() ?? "10.0.2.15";
        string header =
            $"POST {path} HTTP/1.1\r\n HTTP/1.1\r\nHOST: {host}\r\n"
            + "User-Agent: remoteplay Windows\r\nConnection: close\r\n"
            + $"Content-Length: {prefix.Length + inner.Length}\r\n{version}\r\n";
        return [.. Encoding.ASCII.GetBytes(header), .. prefix, .. Transform(aes, inner, true)];
    }

    // CFB128 on the wire accepts a partial final block. .NET requires whole blocks.
    private static byte[] Transform(Aes aes, byte[] data, bool encrypt)
    {
        int length = data.Length;
        Array.Resize(ref data, (length + 15) & ~15);
        byte[] result = encrypt
            ? aes.EncryptCfb(data, aes.IV, PaddingMode.None, 128)
            : aes.DecryptCfb(data, aes.IV, PaddingMode.None, 128);
        Array.Resize(ref result, length);
        return result;
    }

    private static async Task<byte[]> ReadResponse(Stream stream, CancellationToken token)
    {
        byte[] buffer = new byte[Limit];
        int used = 0,
            end;
        do
        {
            if (used == Limit)
                throw new InvalidDataException("配对应答头过长。");
            int count = await stream.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0)
                throw new EndOfStreamException();
            used += count;
            end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
        } while (end < 0);

        string[] lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        if (lines[0].Split(' ') is not ["HTTP/1.1" or "HTTP/1.0", "200", ..])
            throw new InvalidDataException("主机拒绝配对，请检查配对码。");
        var headers = Fields(lines.Skip(1));
        if (
            !int.TryParse(headers.GetValueOrDefault("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size is <= 0 or > Limit
        )
            throw new InvalidDataException("配对应答长度无效。");
        int received = used - end - 4;
        if (received > size)
            throw new InvalidDataException("配对应答超出声明长度。");
        byte[] body = new byte[size];
        buffer.AsSpan(end + 4, received).CopyTo(body);
        await stream.ReadExactlyAsync(body.AsMemory(received), token).ConfigureAwait(false);
        return body;
    }

    private static Dictionary<string, string> Fields(IEnumerable<string> lines)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            if (line.Length == 0)
                continue;
            int colon = line.IndexOf(':');
            if (colon <= 0 || !fields.TryAdd(line[..colon], line[(colon + 1)..].TrimStart()))
                throw new InvalidDataException("配对应答字段无效。");
        }
        return fields;
    }

    private static RegistrationData Parse(byte[] clear, int target, uint consolePin)
    {
        var fields = Fields(Encoding.UTF8.GetString(clear).TrimEnd('\0').Split("\r\n"));
        string model = target == Ps5 ? "PS5" : "PS4";
        byte[] Hex(string name, int size, bool pad = false)
        {
            string value = fields.GetValueOrDefault(name, "");
            byte[] bytes = new byte[size];
            if (
                value.Length == 0
                || Convert.FromHexString(value, bytes, out _, out int written)
                    != System.Buffers.OperationStatus.Done
                || (!pad && written != size)
            )
                throw new InvalidDataException($"配对应答中的 {name} 无效。");
            return bytes;
        }
        byte[] Text(string name, int size)
        {
            string value = fields.GetValueOrDefault(name, "");
            if (Encoding.UTF8.GetByteCount(value) >= size || value.Contains('\0'))
                throw new InvalidDataException($"配对应答中的 {name} 无效。");
            byte[] bytes = new byte[size];
            Encoding.UTF8.GetBytes(value, bytes);
            return bytes;
        }
        string type = fields.GetValueOrDefault("RP-KeyType", "0");
        bool hex = type.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (
            !uint.TryParse(hex ? type[2..] : type, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out uint keyType)
        )
            throw new InvalidDataException("配对应答中的 RP-KeyType 无效。");
        return new RegistrationData
        {
            Target = target,
            Pin = consolePin,
            KeyType = keyType,
            Mac = Hex(model + "-Mac", 6),
            Key = Hex("RP-Key", 16),
            RegKey = Hex(model + "-RegistKey", 16, true),
            Name = Text(model + "-Nickname", 32),
            Ssid = Text("AP-Ssid", 48),
            Bssid = Text("AP-Bssid", 32),
            ApKey = Text("AP-Key", 80),
            ApName = Text("AP-Name", 32),
        };
    }
}
