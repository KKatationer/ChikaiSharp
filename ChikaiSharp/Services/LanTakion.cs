// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Diagnostics;
using System.Security.Cryptography;
using ChikaiSharp.Models;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ChikaiSharp.Services;

internal sealed class LanTakion(LocalDatagrams udp, int version, int port, Action connected, Action disconnected, Action<byte[], int> message, Action<LanAv> av, Action<uint> ack) : IDisposable
{
    private const uint Window = 0x19000;
    private const ushort Streams = 100;
    private const byte Data = 0;
    private const byte Init = 1;
    private const byte InitAck = 2;
    private const byte DataAck = 3;
    private const byte Cookie = 10;
    private const byte CookieAck = 11;
    private readonly object sendGate = new object();
    private DatagramChannel transport = null!;
    private bool ready;
    private volatile bool disposed;
    private uint localTag;
    private uint remoteTag;
    private uint nextSend;
    private uint nextReceive;
    private LanCipher? outbound;
    private volatile LanCipher? inbound;
    private ulong sendPosition;
    private ulong receivePosition;

    internal int Mtu { get; set; } = 1454;

    internal void Start()
    {
        lock (sendGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (transport != null)
                throw new InvalidOperationException("Takion 已启动。");
            if ((version, port) is not ((7, 9297) or (9 or 12, 9296)))
                throw new ArgumentException("Takion 版本或端口无效。");
            transport = udp.Open(port, true);
            transport.Start(Run);
        }
    }

    public void Dispose()
    {
        lock (sendGate)
        {
            if (disposed)
                return;
            disposed = true;
            ready = false;
        }
        if (transport != null)
            udp.Close(transport);
    }

    internal void SetCiphers(LanCipher local, LanCipher remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        lock (sendGate)
        {
            RequireReady();
            if (version == 7 || outbound != null)
                throw new InvalidOperationException("Takion 密钥状态无效。");
            outbound = local;
            inbound = remote;
        }
    }

    private void RequireReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ready)
            throw new InvalidOperationException("Takion 尚未连接。");
    }

    private void Run()
    {
        try
        {
            byte[] buffer = new byte[65535];
            Handshake(buffer);
            lock (sendGate)
            {
                if (disposed)
                    return;
                ready = true;
            }
            connected();
            Action<byte[]> resend = bytes => transport.Send(bytes);
            while (!disposed)
            {
                while (!disposed && inbound != null && postponed.TryDequeue(out var saved))
                    Receive(saved);
                if (disposed)
                    break;
                int retry = transport.Reliable.Resend(Environment.TickCount64, resend);
                int wait = FlushVideo();
                if (disposed)
                    break;
                int count = transport.Receive(buffer, Math.Min(retry, wait));
                if (count == LocalDatagrams.Canceled)
                    break;
                if (count > 0 && !disposed)
                    Receive(buffer.AsSpan(0, count));
            }
        }
        catch (Exception ex)
            when (ex
                    is System.Net.Sockets.SocketException
                        or System.IO.IOException
                        or System.IO.InvalidDataException
                        or OperationCanceledException
                        or ArgumentException
                        or TimeoutException
                        or InvalidOperationException
                        or System.Security.Cryptography.CryptographicException
                        or OverflowException
            )
        {
            if (!disposed)
                System.Diagnostics.Trace.WriteLine($"Takion {port}: {ex.GetType().Name} (0x{ex.HResult:X8})");
        }
        finally
        {
            lock (sendGate)
                ready = false;
            disconnected();
        }
    }

    private byte[] Control(byte chunk, int length)
    {
        byte[] packet = new byte[17 + length];
        WriteUInt32BigEndian(packet.AsSpan(1), remoteTag);
        packet[13] = chunk;
        WriteUInt16BigEndian(packet.AsSpan(15), checked((ushort)(length + 4)));
        return packet;
    }

    private bool ValidControl(ReadOnlySpan<byte> packet) =>
        packet.Length >= 17
        && packet[0] == 0
        && ReadUInt32BigEndian(packet[1..]) == localTag
        && ReadUInt16BigEndian(packet[15..]) == packet.Length - 13;

    private void Handshake(Span<byte> buffer)
    {
        do
        {
            RandomNumberGenerator.Fill(buffer[..4]);
            localTag = ReadUInt32BigEndian(buffer);
        } while (localTag == 0);
        nextSend = localTag;
        var init = Control(Init, 16);
        WriteUInt32BigEndian(init.AsSpan(17), localTag);
        WriteUInt32BigEndian(init.AsSpan(21), Window);
        WriteUInt16BigEndian(init.AsSpan(25), Streams);
        WriteUInt16BigEndian(init.AsSpan(27), Streams);
        WriteUInt32BigEndian(init.AsSpan(29), nextSend);
        Exchange(init, InitAck, 65, buffer);
        // Takion starts at the peer tag, not the advertised SCTP initial TSN.
        nextReceive = remoteTag = ReadUInt32BigEndian(buffer[17..]);
        if (
            remoteTag == 0
            || ReadUInt16BigEndian(buffer[25..]) is 0 or > Streams
            || ReadUInt16BigEndian(buffer[27..]) < Streams
        )
            throw new InvalidOperationException("Takion INIT_ACK 无效。");
        var cookie = Control(Cookie, 32);
        buffer.Slice(33, 32).CopyTo(cookie.AsSpan(17));
        Exchange(cookie, CookieAck, 17, buffer);
    }

    private void Exchange(byte[] request, byte expected, int size, Span<byte> buffer)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            transport.Send(request);
            long deadline = Environment.TickCount64 + 5000;
            while (true)
            {
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0)
                    break;
                int count = transport.Receive(buffer, remaining);
                if (count == LocalDatagrams.Canceled)
                    throw new OperationCanceledException();
                if (count == LocalDatagrams.Timeout)
                    break;
                if (
                    count == size
                    && ValidControl(buffer[..count])
                    && buffer[13] == expected
                    && buffer[14] == 0
                    && ReadUInt64BigEndian(buffer[5..]) == 0
                )
                    return;
            }
        }
        throw new TimeoutException("Takion 握手超时。");
    }

    // All new transmissions reserve positions under sendGate. Retries reuse the exact wire image.
    private ulong Reserve(int size)
    {
        ulong position = sendPosition;
        // takion.c adds the remainder, not the complement to the next block.
        sendPosition = checked(position + (ulong)(size + size % 16));
        return position;
    }

    private void SignControl(Span<byte> packet, int offset, int size)
    {
        if (outbound == null)
            return;
        ulong position = Reserve(size);
        // Both fields are zero in the MAC input for control and congestion only.
        packet.Slice(offset, 8).Clear();
        outbound.Mac(packet, position, packet.Slice(offset, 4));
        WriteUInt32BigEndian(packet[(offset + 4)..], unchecked((uint)position));
    }

    internal uint SendMessage(byte[] data, int channel)
    {
        if ((uint)channel >= Streams || data.Length == 0)
            throw new ArgumentException("Takion 消息无效。");
        lock (sendGate)
        {
            RequireReady();
            int mtu = Mtu;
            if (mtu is <= 76 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(Mtu));
            int offset = 0;
            while (offset < data.Length)
            {
                // BIG: only the first DATA fragment carries the protobuf type byte.
                int header = offset == 0 ? 26 : 25;
                int size = Math.Min(mtu - 50 - header, data.Length - offset);
                var packet = Control(Data, header - 17 + size);
                packet[14] = (byte)(offset + size == data.Length ? 1 : 0);
                WriteUInt32BigEndian(packet.AsSpan(17), nextSend);
                WriteUInt16BigEndian(packet.AsSpan(21), (ushort)channel);
                data.AsSpan(offset, size).CopyTo(packet.AsSpan(header));
                SignControl(packet, 5, size);
                transport.Reliable.Track(nextSend, packet, Environment.TickCount64);
                nextSend = unchecked(nextSend + 1);
                transport.Send(packet);
                offset += size;
            }
            return unchecked(nextSend - 1);
        }
    }

    private void Acknowledge()
    {
        lock (sendGate)
        {
            if (!ready)
                return;
            var packet = Control(DataAck, 12);
            WriteUInt32BigEndian(packet.AsSpan(17), unchecked(nextReceive - 1));
            WriteUInt32BigEndian(packet.AsSpan(21), Window);
            SignControl(packet, 5, packet.Length);
            transport.Send(packet);
        }
    }

    internal void Congestion(ushort received, ushort lost)
    {
        lock (sendGate)
        {
            RequireReady();
            if (outbound == null)
                throw new InvalidOperationException("Takion 密钥未就绪。");
            Span<byte> packet = stackalloc byte[15];
            packet.Clear();
            packet[0] = 5;
            WriteUInt16BigEndian(packet[3..], received);
            WriteUInt16BigEndian(packet[5..], lost);
            SignControl(packet, 7, packet.Length);
            transport.Send(packet);
        }
    }

    internal void Feedback(Span<byte> data)
    {
        if (
            data.Length is < 14 or > 57
            || data[0] is not (1 or 6)
            || data[0] == 6 && data.Length != (version == 12 ? 40 : 37)
        )
            throw new ArgumentException("反馈数据无效。");
        SendEncrypted(data, 12, 4, 8);
    }

    internal void Microphone(Span<byte> packet)
    {
        int header = version == 12 ? 20 : 19;
        if (
            packet.Length != header + 120
            || packet[0] != 3
            || packet[9] != 5
            || ReadUInt32BigEndian(packet[5..]) != 0x22821
        )
            throw new ArgumentException("麦克风数据无效。");
        SendEncrypted(packet, header, 14, 10);
    }

    private void SendEncrypted(Span<byte> packet, int header, int keyOffset, int macOffset)
    {
        lock (sendGate)
        {
            RequireReady();
            if (outbound == null)
                throw new InvalidOperationException("Takion 密钥未就绪。");
            ulong position = Reserve(packet.Length - header + 16);
            outbound.Crypt(packet[header..], position + 16);
            WriteUInt32BigEndian(packet[keyOffset..], unchecked((uint)position));
            var tag = packet.Slice(macOffset, 4);
            tag.Clear();
            outbound.Mac(packet, position, tag);
            transport.Send(packet);
        }
    }

    internal void SendRaw(byte[] data)
    {
        lock (sendGate)
        {
            RequireReady();
            if (version != 7 || data.Length is < 18 or > 65507 || (data[0] & 15) is not (2 or 3))
                throw new ArgumentException("仅允许 Senkusha 探测包。");
            transport.Send(data);
        }
    }

    private readonly Queue<byte[]> postponed = new Queue<byte[]>();
    private readonly Dictionary<uint, byte[]> controls = new Dictionary<uint, byte[]>();
    private readonly uint[] acknowledged = new uint[1024];
    private bool bootstrapDelivered;

    private void Receive(Span<byte> packet)
    {
        int type = packet[0] & 15;
        if (type == 0)
        {
            if (!ValidControl(packet))
                return;
            switch (packet[13])
            {
                case Data:
                    if (
                        packet.Length < 26
                        || packet[14] != 1
                        || ReadUInt16BigEndian(packet[21..]) >= Streams
                        || ReadUInt16BigEndian(packet[23..]) != 0
                        || packet[25] is not (0 or 7 or 9 or 11)
                    )
                        return;
                    break;
                case DataAck:
                    if (
                        packet.Length != 29
                        || packet[14] != 0
                        || ReadUInt32BigEndian(packet[25..]) != 0
                    )
                        return;
                    break;
                default:
                    return;
            }
        }
        else if (type is not (2 or 3) || packet.Length < 18)
            return;

        var cipher = inbound;
        ulong position = 0;
        if (cipher != null)
        {
            if (!Authenticate(cipher, packet, type == 0, out position))
                return;
        }
        else if (version != 7)
        {
            // Only the initial BANG and plaintext BIG acknowledgments precede key installation.
            // Keep early protected packets intact until they can pass the normal MAC check.
            if (
                type != 0
                || ReadUInt64BigEndian(packet[5..]) != 0
                || packet[13] == Data
                    && (
                        bootstrapDelivered
                        || packet[25] != 0
                        || ReadUInt32BigEndian(packet[17..]) != nextReceive
                    )
            )
            {
                if (postponed.Count < 32)
                    postponed.Enqueue(packet.ToArray());
                return;
            }
        }

        if (type != 0)
            ReceiveAv(packet, type == 2, cipher, position);
        else if (packet[13] == DataAck)
            ReceiveAck(ReadUInt32BigEndian(packet[17..]));
        else
            ReceiveData(packet);
    }

    private bool Authenticate(LanCipher cipher, Span<byte> packet, bool control, out ulong position)
    {
        int offset = control ? 5 : 10;
        uint low = ReadUInt32BigEndian(packet[(offset + 4)..]);
        uint previous = unchecked((uint)receivePosition);
        ulong high = receivePosition >> 32;
        if (low < previous && previous - low > 0x80000000u)
            high++;
        else if (low > previous && low - previous > 0x80000000u && high != 0)
            high--;
        position = (high << 32) | low;
        if (high > uint.MaxValue || position > ulong.MaxValue - (ulong)packet.Length - 16)
            return false;

        Span<byte> actual = stackalloc byte[4];
        Span<byte> expected = stackalloc byte[4];
        packet.Slice(offset, 4).CopyTo(actual);
        packet.Slice(offset, control ? 8 : 4).Clear();
        cipher.Mac(packet, position, expected);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            return false;
        receivePosition = position;
        return true;
    }

    private void ReceiveAck(uint sequence)
    {
        int count;
        lock (sendGate)
        {
            // Reject future cumulative ACKs before touching ReliableDatagrams' high-water mark.
            if (!ready || unchecked(nextSend - sequence) is 0 or > 0x7fffffffu)
                return;
            count = transport.Ack(sequence, acknowledged);
        }
        for (int i = 0; i < count && !disposed; i++)
            ack(acknowledged[i]);
    }

    private void ReceiveData(ReadOnlySpan<byte> packet)
    {
        uint sequence = ReadUInt32BigEndian(packet[17..]);
        uint distance = unchecked(sequence - nextReceive);
        if (distance >= 0x80000000u)
        {
            Acknowledge(); // Retransmission after a lost cumulative ACK.
            return;
        }
        if (distance >= 16)
            return;
        if (distance != 0)
        {
            if (!controls.ContainsKey(sequence))
                controls.Add(sequence, packet[25..].ToArray());
            return;
        }
        bootstrapDelivered = true;
        nextReceive = unchecked(nextReceive + 1);
        message(packet[26..].ToArray(), packet[25]);
        while (!disposed && controls.Remove(nextReceive, out var saved))
        {
            nextReceive = unchecked(nextReceive + 1);
            message(saved[1..], saved[0]);
        }
        Acknowledge();
    }

    private void ReceiveAv(Span<byte> packet, bool video, LanCipher? cipher, ulong position)
    {
        int header = video
            ? 21
            : version switch
            {
                7 => 18,
                9 => 19,
                _ => 20,
            };
        if ((packet[0] & 0x10) != 0)
            header += 3;
        if (
            packet.Length < header
            || version != 7 && (packet.Length == header || video && packet.Length < 25)
        )
            return;
        bool haptics = !video && version == 12 && packet[header - 1] == 2;
        uint layout = ReadUInt32BigEndian(packet[5..]);
        int unit,
            total,
            fec;
        if (video || version == 7)
        {
            unit = (int)(layout >> 21);
            total = (int)((layout >> 10) & 0x7ff) + 1;
            fec = (int)(layout & 0x3ff);
            if (version != 7 && (unit >= total || fec >= total))
                return;
        }
        else
        {
            unit = (int)(layout >> 24);
            total = (int)((layout >> 16) & 255) + 1;
            fec = (int)(layout & 0xffff);
            if (
                packet[9] != 5
                || (fec & 15) + ((fec >> 4) & 15) != total
                || total * (fec >> 8) != packet.Length - header
            )
                return;
        }
        var payload = packet[header..];
        cipher?.Crypt(payload, position + 16);
        var item = new LanAv(video, haptics, ReadUInt16BigEndian(packet[1..]), ReadUInt16BigEndian(packet[3..]), unit, total, fec, packet[9], video ? packet[20] >> 5 : 0, payload.ToArray());
        if (video)
            QueueVideo(item);
        else
            av(item);
    }

    private readonly Dictionary<ushort, LanAv> videoQueue = new Dictionary<ushort, LanAv>();
    private ushort? videoHead;
    private long gapStart;

    private void QueueVideo(LanAv item)
    {
        ushort head = videoHead ??= unchecked((ushort)(item.PacketIndex - item.UnitIndex));
        int ahead = unchecked((short)(item.PacketIndex - head));
        if (ahead < 0)
            return;
        if (ahead >= 64)
        {
            // Slide the 64-slot window without iterating over arbitrarily large losses.
            videoHead = unchecked((ushort)(item.PacketIndex - 63));
            foreach (ushort index in videoQueue.Keys)
                if (unchecked((ushort)(index - head)) < ahead - 63)
                    videoQueue.Remove(index);
        }
        videoQueue.TryAdd(item.PacketIndex, item);
        FlushVideo();
    }

    private int FlushVideo()
    {
        while (!disposed && videoQueue.Count != 0)
        {
            ushort head = videoHead!.Value;
            if (videoQueue.Remove(head, out var item))
            {
                gapStart = 0;
                videoHead = unchecked((ushort)(head + 1));
                av(item);
                continue;
            }
            if (gapStart == 0)
                gapStart = Stopwatch.GetTimestamp();
            double remaining = 16 - Stopwatch.GetElapsedTime(gapStart).TotalMilliseconds;
            if (remaining > 0)
                return (int)Math.Ceiling(remaining);
            do
            {
                head = unchecked((ushort)(head + 1));
            } while (!videoQueue.ContainsKey(head));
            videoHead = head;
        }
        return int.MaxValue;
    }
}
