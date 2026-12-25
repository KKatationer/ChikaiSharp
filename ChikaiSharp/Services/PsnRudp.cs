// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChikaiSharp.Models;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ChikaiSharp.Services;

internal sealed class PsnRudp : IDisposable
{
    private readonly bool ps5;
    private readonly byte[] account;
    private readonly PsnRegistrationContext secrets;

    internal Socket Socket
    {
        get;
    }

    internal IPEndPoint Peer
    {
        get;
    }

    private readonly byte[] buffer = new byte[65536];
    private readonly byte[] header = RandomNumberGenerator.GetBytes(4);
    private ushort next = (ushort)RandomNumberGenerator.GetInt32(0x1ff, 0x5fff);
    private ushort expected;

    internal enum Phase
    {
        New,
        Registering,
        Registered,
        Opening,
        Session,
        Attached,
        Control,
        Switching,
        Streaming,
        Closed,
    }

    private Phase phase;
    private readonly object gate = new object();

    internal PsnRudp(Socket socket, bool ps5, byte[] account, byte[] data1, byte[] data2, byte[] customData1)
    {
        if (
            !socket.Connected
            || socket.SocketType != SocketType.Dgram
            || socket.ProtocolType != ProtocolType.Udp
            || socket.LocalEndPoint is not IPEndPoint local
            || socket.RemoteEndPoint is not IPEndPoint peer
            || account.Length != 8
            || data1.Length != 16
            || data2.Length != 16
            || customData1.Length != 16
        )
            throw new ArgumentException("PSN 控制连接或注册参数无效。");
        static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        Socket = socket;
        Peer = new(Normalize(peer.Address), peer.Port);
        this.ps5 = ps5;
        this.account = account.ToArray();
        secrets = new(Normalize(local.Address), data1.ToArray(), data2.ToArray(), customData1.ToArray());
    }

    internal void Move(Phase from, Phase to)
    {
        lock (gate)
        {
            if (phase != from)
                throw new InvalidOperationException("PSN 控制连接状态无效。");
            phase = to;
        }
    }

    internal async Task<RegistrationData> RegisterAsync(CancellationToken cancel)
    {
        Move(Phase.New, Phase.Registering);
        cancel.ThrowIfCancellationRequested();
        int target = ps5 ? 1000100 : 1000;
        using var aes = Aes.Create();
        byte[] request = LocalRegistration.Request(target, account, null, 0, RandomNumberGenerator.GetBytes(16), aes, secrets);
        using var stream = new MemoryStream(await Exchange(request, false, cancel).ConfigureAwait(false));
        var result = await LocalRegistration
            .Response(stream, aes, target, 0, cancel)
            .ConfigureAwait(false);
        if (result.RegKey[0] == 0)
            throw new InvalidDataException("PSN 注册凭据无效。");
        Move(Phase.Registering, Phase.Registered);
        return result;
    }

    internal async Task<LocalSessionRequest> OpenAsync(byte[] reg, CancellationToken cancel)
    {
        Move(Phase.Registered, Phase.Opening);
        var session = await LocalSessionRequest
            .OpenAsync(Peer.Address.ToString(), ps5, reg, cancel, Peer.Port, 30000, this)
            .ConfigureAwait(false);
        await Task.Delay(10, cancel).ConfigureAwait(false);
        Move(Phase.Opening, Phase.Session);
        return session;
    }

    internal void Attach(LocalControl control)
    {
        Move(Phase.Session, Phase.Attached);
        control.Attach(this);
    }

    internal static ushort After(ushort value) => unchecked((ushort)(value + 1));

    private ushort Take()
    {
        ushort value = next;
        next = After(value);
        return value;
    }

    internal static byte[] Packet(ushort type, ushort seq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 4095 - 10)
            throw new InvalidDataException("RUDP 帧过长。");
        byte[] bytes = new byte[10 + payload.Length];
        WriteUInt16BigEndian(bytes, (ushort)(0xc000 | bytes.Length));
        WriteUInt32BigEndian(bytes.AsSpan(2), 0x244f244f);
        WriteUInt16BigEndian(bytes.AsSpan(6), type);
        WriteUInt16BigEndian(bytes.AsSpan(8), seq);
        payload.CopyTo(bytes.AsSpan(10));
        return bytes;
    }

    private byte[] Hello(ushort type, byte[] cookie) =>
        Packet(type, Take(), [0x0b, 1, 1, 0, 1, 0, .. header, 5, 0x82, .. cookie]);

    internal static byte[] Session(ushort seq, ushort ack, byte[] request) =>
        [
            .. Packet(0x2030, seq, [(byte)(ack >> 8), (byte)(ack & 255)]),
            .. Packet(0x0230, seq, request),
        ];

    private byte[] Ack(ushort ack) =>
        Packet(0x2430, next, [(byte)(ack >> 8), (byte)(ack & 255), 0, 0x92]);

    internal readonly record struct Frame(byte Kind, byte[] Data)
    {
        internal ushort Seq => ReadUInt16BigEndian(Data);
    }

    // Validate the entire datagram before consuming any ACK or advancing cipher state.
    internal static List<Frame>? Decode(ReadOnlySpan<byte> bytes)
    {
        List<Frame> frames = [];
        while (!bytes.IsEmpty)
        {
            if (
                bytes.Length < 8
                || frames.Count >= 64
                || (bytes[0] & 0xf0) != 0xc0
                || ReadUInt32BigEndian(bytes[2..]) != 0x244f244f
            )
                return null;
            int length = ReadUInt16BigEndian(bytes) & 0xfff;
            byte kind = bytes[6];
            int min = kind switch
            {
                0xc0 => 0,
                0xd0 => 8,
                0x24 or 0x36 or 0x20 => 4,
                _ => 2,
            };
            if (length < 8 + min || length > bytes.Length)
                return null;
            frames.Add(new(kind, bytes[8..length].ToArray()));
            bytes = bytes[length..];
        }
        return frames.Count == 0 ? null : frames;
    }

    private async Task<List<Frame>> Read(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = await Socket
                .ReceiveAsync(buffer.AsMemory(), SocketFlags.None, token)
                .ConfigureAwait(false);
            if (Decode(buffer.AsSpan(0, n)) is { } frames)
                return frames;
        }
    }

    private async Task<Frame> Round(Func<byte[]> build, byte kind, CancellationToken token, int attempts = 3)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1000);
            byte[] bytes = build();
            try
            {
                if (
                    await Socket
                        .SendAsync(bytes.AsMemory(), SocketFlags.None, timeout.Token)
                        .ConfigureAwait(false) != bytes.Length
                )
                    throw new IOException("RUDP 发送不完整。");
                while (true)
                {
                    var frames = await Read(timeout.Token).ConfigureAwait(false);
                    for (int i = 0; i < frames.Count; i++)
                    {
                        Frame f = frames[i];
                        if (kind != 2)
                        {
                            if (f.Kind == kind)
                                return f;
                            continue;
                        }
                        if (
                            (f.Kind & 15) is not (2 or 6)
                            || !f.Data.AsSpan(2).StartsWith("HTTP/"u8)
                        )
                            continue;
                        if (f.Data.AsSpan(2).IndexOf("\r\n\r\n"u8) < 0)
                            throw new InvalidDataException("RUDP HTTP 应答不完整。");
                        if (phase == Phase.Attached)
                            trailing.AddRange(frames.Skip(i + 1));
                        return f;
                    }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                System.Diagnostics.Trace.WriteLine($"PSN RUDP {kind:X2} 应答超时（{attempt + 1}/{attempts}）。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        throw new TimeoutException($"RUDP 应答超时（{kind:X2}）。");
    }

    internal async Task<byte[]> Exchange(byte[] request, bool control, CancellationToken token)
    {
        var init = await Round(() => Hello(0x8030, []), 0xd0, token).ConfigureAwait(false);
        var cookie = await Round(() => Hello(0x9030, init.Data[8..]), 0xa0, token)
            .ConfigureAwait(false);
        var reply = await Round(() => Session(Take(), After(cookie.Seq), request), 2, token, control ? 6 : 3)
            .ConfigureAwait(false);
        expected = After(reply.Seq);
        if (control)
        {
            token.ThrowIfCancellationRequested();
            SendRaw(Ack(expected));
            Move(Phase.Attached, Phase.Control);
        }
        else
        {
            try
            {
                await Round(() => Ack(expected), 0xc0, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                System.Diagnostics.Trace.WriteLine("PSN RUDP 已收到完整 HTTP 应答，但未收到 FINISH。");
            }
        }
        token.ThrowIfCancellationRequested();
        return reply.Data[2..];
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (phase == Phase.Closed)
                return;
            phase = Phase.Closed;
            Stop();
            Socket.Dispose();
            pending.Clear();
            CryptographicOperations.ZeroMemory(account);
            CryptographicOperations.ZeroMemory(secrets.Data1);
            CryptographicOperations.ZeroMemory(secrets.Data2);
            CryptographicOperations.ZeroMemory(secrets.Custom);
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private readonly Queue<PendingRudpPacket> pending = new Queue<PendingRudpPacket>();

    private readonly TaskCompletionSource switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private long? heartbeat;
    private readonly List<Frame> trailing = [];
    private readonly Dictionary<ushort, byte[]> reorder = new Dictionary<ushort, byte[]>();
    private readonly Queue<byte[]> received = new Queue<byte[]>();

    private void SendRaw(byte[] bytes)
    {
        if (Socket.Send(bytes) != bytes.Length)
            throw new IOException("RUDP 发送不完整。");
    }

    internal void Send(ReadOnlySpan<byte> message)
    {
        lock (gate)
        {
            if (
                phase is not (Phase.Control or Phase.Switching or Phase.Streaming)
                || pending.Count >= 16
            )
                throw new IOException("RUDP 控制发送窗口不可用。");
            byte[] bytes = Packet(0x0230, next, message);
            SendRaw(bytes);
            next = After(next);
            pending.Enqueue(new(next, bytes));
            if (ReadUInt16BigEndian(message[4..]) == 0x1fe)
                heartbeat = Environment.TickCount64;
        }
    }

    // Called even when the control worker has no incoming packets or commands.
    internal void Tick()
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            foreach (var item in pending)
            {
                if (now - item.Sent < 400)
                    continue;
                if (item.Tries++ >= 25)
                    throw new IOException("RUDP 控制应答超时。");
                SendRaw(item.Bytes);
                item.Sent = now;
            }
            if (heartbeat is long last && now - last >= 4950)
                Send([0, 0, 0, 0, 1, 0xfe, 0, 0]);
        }
    }

    internal static void Retire(Queue<PendingRudpPacket> window, ushort ack)
    {
        // Only an ACK within the live, contiguous 16-bit window can retire packets.
        if (!window.TryPeek(out var first))
            return;
        int count = unchecked((ushort)(ack - first.Ack)) + 1;
        if (count > window.Count)
            return;
        while (count-- > 0)
            window.Dequeue();
    }

    internal static byte[]? ControlFrame(Frame frame)
    {
        int offset = frame.Kind switch
        {
            0x12 => 8,
            0x26 => 6,
            0x02 or 0x36 => 2,
            _ => 4,
        };
        if (frame.Data.Length < offset + 8)
            return null;
        var message = frame.Data.AsSpan(offset);
        if (ReadUInt32BigEndian(message) != message.Length - 8 || message.Length > 512)
            return null;
        return message.ToArray();
    }

    private void Accept(Frame frame)
    {
        if (frame.Kind == 0xc0)
            throw new EndOfStreamException("主机关闭了 RUDP 控制连接。");
        if (frame.Kind is 0x24 or 0x12 or 0x26 or 0x36 && frame.Data.Length >= 4)
            Retire(pending, ReadUInt16BigEndian(frame.Data.AsSpan(2)));
        if (frame.Kind is 0x24 or 0x20 or 0xd0 or 0xa0)
            return;

        // Deliver each ciphertext once and in order: RPCrypt has an implicit counter.
        if (unchecked((ushort)(frame.Seq - expected)) < 16 && ControlFrame(frame) is { } message)
        {
            reorder.TryAdd(frame.Seq, message);
            while (reorder.Remove(expected, out var current))
            {
                received.Enqueue(current);
                expected = After(expected);
            }
        }
        SendRaw(Ack(expected));
    }

    internal async Task<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancel)
    {
        while (received.Count == 0)
        {
            cancel.ThrowIfCancellationRequested();
            var frames = trailing.Count > 0 ? trailing : await Read(cancel).ConfigureAwait(false);
            lock (gate)
            {
                foreach (var frame in frames)
                    Accept(frame);
                trailing.Clear();
            }
        }
        byte[] bytes = received.Dequeue();
        if (bytes.Length > destination.Length)
            throw new InvalidDataException("RUDP 控制消息超出缓冲区。");
        bytes.AsMemory().CopyTo(destination);
        return bytes.Length;
    }

    internal void Switch(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        lock (gate)
        {
            Move(Phase.Control, Phase.Switching);
            // Type 0x0d is sent outside RPCrypt and acknowledged by control message 0x34.
            Send([0, 0, 0, 16, 0, 0x0d, 0, 0, .. RandomNumberGenerator.GetBytes(16)]);
        }
        switched.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel).GetAwaiter().GetResult();
        Move(Phase.Switching, Phase.Streaming);
    }

    internal void ConfirmSwitch()
    {
        lock (gate)
        {
            if (phase != Phase.Switching)
                throw new InvalidDataException("意外的串流切换应答。");
            switched.TrySetResult();
        }
    }

    internal void Stop() => switched.TrySetCanceled();
}
