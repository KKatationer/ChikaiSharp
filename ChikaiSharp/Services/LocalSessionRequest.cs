using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ChikaiSharp.Services;

internal sealed class LocalSessionRequest
{
    internal string Address
    {
        get;
    }

    internal int Target
    {
        get;
    }

    internal byte[] Nonce
    {
        get;
    }

    private LocalSessionRequest(IPAddress address, int target, byte[] nonce)
    {
        Address = address.ToString();
        Target = target;
        Nonce = nonce;
    }

    internal static async Task<LocalSessionRequest> OpenWhenAvailableAsync(
        string host,
        bool ps5,
        byte[] registration,
        CancellationToken cancel,
        Action waiting,
        int port = 9295,
        PsnRudp? remote = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        bool busy = false;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    return await OpenAsync(
                        host,
                        ps5,
                        registration,
                        deadline.Token,
                        port,
                        remote == null ? 5000 : 30000,
                        remote);
                }
                catch (SessionBusyException)
                {
                    if (!busy)
                    {
                        busy = true;
                        deadline.CancelAfter(TimeSpan.FromSeconds(20));
                        waiting();
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new SessionBusyException();
        }
    }

    internal static async Task<LocalSessionRequest> OpenAsync(string host, bool ps5, byte[] registration, CancellationToken cancel, int port = 9295, int timeoutMs = 5000, PsnRudp? remote = null)
    {
        if (registration.Length != 16 || registration[0] == 0)
            throw new InvalidOperationException("主机的配对数据不完整。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeoutMs);
        var token = deadline.Token;
        try
        {
            int target = ps5 ? 1000100 : 1000;
            IPAddress? selected = remote?.Peer.Address;
            var tried = new HashSet<int>();
            while (tried.Add(target))
            {
                token.ThrowIfCancellationRequested();
                using var client =
                    remote == null
                        ? new TcpClient(Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork)
                        : null;
                if (client != null)
                {
                    if (Socket.OSSupportsIPv6)
                        client.Client.DualMode = true;
                    if (selected == null)
                        await client.ConnectAsync(host, port, token).ConfigureAwait(false);
                    else
                        await client.ConnectAsync(selected, port, token).ConfigureAwait(false);
                    selected = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                    if (selected.IsIPv4MappedToIPv6)
                        selected = selected.MapToIPv4();
                }
                byte[] request = Format(selected!, port, target, registration);
                Stream stream;
                try
                {
                    if (remote != null)
                        stream = new MemoryStream(await remote.Exchange(request, false, token).ConfigureAwait(false));
                    else
                    {
                        stream = client!.GetStream();
                        await stream.WriteAsync(request, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(request);
                }

                using var responseStream = stream;
                var response = await ReadAsync(stream, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (response.Nonce != null)
                    return new(selected!, target, response.Nonce);
                if (!ps5 && response.Reason is 0x80108b11 or 0x80108bff && response.Version != null)
                {
                    target = response.Version switch
                    {
                        "8.0" => 800,
                        "5.0" or "9.0" => 900,
                        "10.0" => 1000,
                        _ => throw new InvalidOperationException("主机不支持当前远程游玩协议版本。"),
                    };
                    continue;
                }
                throw response.Reason switch
                {
                    0x80108b10 => new SessionBusyException(),
                    0x80108b09 or 0x80108b02 => new InvalidOperationException("主机拒绝了配对记录，请核对账号和注册信息。"),
                    0x80108b15 => new InvalidOperationException("主机的远程游玩服务异常退出。"),
                    0x80108b11 => new InvalidOperationException("主机不支持当前远程游玩协议版本。"),
                    _ => new IOException($"远程游玩服务尚未接受会话请求（0x{response.Reason:X8}）。"),
                };
            }
            throw new InvalidOperationException("远程游玩协议版本协商未达成一致。");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException(remote == null ? "局域网会话请求超时。" : "PSN 会话请求超时。");
        }
    }

    private static byte[] Format(IPAddress address, int port, int target, byte[] registration)
    {
        var (path, version) = target switch
        {
            1000100 => ("/sie/ps5/rp/sess/init", "1.0"),
            1000 => ("/sie/ps4/rp/sess/init", "10.0"),
            900 => ("/sce/rp/session", "9.0"),
            800 => ("/sce/rp/session", "8.0"),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        int end = Array.IndexOf(registration, (byte)0);
        var key = registration.AsSpan(0, end < 0 ? registration.Length : end);
        byte[] prefix = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: {address}:{port}\r\n" + "User-Agent: remoteplay Windows\r\nConnection: close\r\nContent-Length: 0\r\nRP-Registkey: ");
        byte[] suffix = Encoding.ASCII.GetBytes($"\r\nRp-Version: {version}\r\n\r\n");
        byte[] bytes = new byte[prefix.Length + 2 * key.Length + suffix.Length];
        prefix.CopyTo(bytes, 0);
        if (!Convert.TryToHexStringLower(key, bytes.AsSpan(prefix.Length, key.Length * 2), out _))
            throw new InvalidOperationException("配对数据编码失败。");
        suffix.CopyTo(bytes, bytes.Length - suffix.Length);
        return bytes;
    }

    internal static async Task<(byte[]? Nonce, uint Reason, string? Version)> ReadAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        int used = 0,
            end;
        do
        {
            if (used == buffer.Length)
                throw new InvalidDataException("会话应答头过长。");
            int count = await stream.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0)
                throw new EndOfStreamException("主机提前关闭了会话请求连接。");
            used += count;
            end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
        } while (end < 0);
        string[] lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        if (
            lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                is not ["HTTP/1.1" or "HTTP/1.0", var status, ..]
            || status.Length != 3
            || !status.All(char.IsAsciiDigit)
        )
            throw new InvalidDataException("会话应答状态无效。");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
                throw new InvalidDataException("会话应答字段无效。");
            string name = line[..colon];
            if (!name.StartsWith("RP-", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!headers.TryAdd(name, line[(colon + 1)..].Trim()))
                throw new InvalidDataException("会话应答包含重复字段。");
        }
        if (status == "200")
        {
            byte[] nonce = new byte[16];
            if (
                !headers.TryGetValue("RP-Nonce", out string? value)
                || !Convert.TryFromBase64String(value, nonce, out int bytes)
                || bytes != nonce.Length
            )
                throw new InvalidDataException("主机返回的会话随机数无效。");
            return (nonce, 0, null);
        }
        string reason = headers.GetValueOrDefault("RP-Application-Reason", "0");
        if (reason.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            reason = reason[2..];
        if (
            !uint.TryParse(reason, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
        )
            throw new InvalidDataException("会话应答错误码无效。");
        return (null, code, headers.GetValueOrDefault("RP-Version"));
    }
}