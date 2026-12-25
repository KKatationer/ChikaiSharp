// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ChikaiSharp.Models;
using Google.Protobuf;
using Tkproto;
using Kind = Tkproto.TakionMessage.Types.PayloadType;

namespace ChikaiSharp.Services;

internal sealed class LanProbe(LocalDatagrams udp, CancellationToken token)
{
    private readonly BlockingCollection<object> replies = new BlockingCollection<object>(64);
    private int ping;

    internal (int Down, int Up, int Rtt) Run()
    {
        using var inbox = replies;
        using var transport = new LanTakion(udp, 7, 9297, () => replies.TryAdd(true), () => replies.TryAdd(false), (bytes, type) =>
        {
            if (type == 0)
                replies.TryAdd(TakionMessage.Parser.ParseFrom(bytes));
        }, packet => replies.TryAdd(packet), sequence => replies.TryAdd(sequence));
        transport.Start();
        Expect(x => x is true);
        transport.SendMessage(new TakionMessage { Type = Kind.Takionprotocolrequest, TakionProtocolRequest = new() { SupportedTakionVersions = { 9u } }, }.ToByteArray(), 1);
        Expect(x => x is TakionMessage { Type: Kind.Takionprotocolrequestack });
        transport.SendMessage(new TakionMessage { Type = Kind.Big, BigPayload = new() { ClientVersion = 9, SessionKey = "", LaunchSpec = "", EncryptedKey = ByteString.Empty, }, }.ToByteArray(), 1);
        Expect(x => x is TakionMessage { Type: Kind.Bang });
        uint Send(SenkushaPayload request) =>
            transport.SendMessage(new TakionMessage { Type = Kind.Senkusha, SenkushaPayload = request }.ToByteArray(), 8);
        void Echo(bool state)
        {
            uint id = Send(new()
            {
                Command = SenkushaPayload.Types.Command.EchoCommand,
                EchoCommand = new()
                {
                    State = state
                },
            });
            Expect(x => x is uint n && n == id);
        }
        Echo(true);
        double elapsed = 0;
        int count = 0;
        for (int i = 0; i < 10; i++)
        {
            long start = Stopwatch.GetTimestamp();
            if (!Ping(transport, 576))
                continue;
            elapsed += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            count++;
        }
        Echo(false);
        if (count == 0)
            throw new TimeoutException("无探测回显。");
        uint request = 0;
        int down = Measure(1454, mtu =>
        {
            uint id = ++request;
            Send(new()
            {
                Command = SenkushaPayload.Types.Command.MtuCommand,
                MtuCommand = new()
                {
                    Id = id,
                    MtuReq = (uint)mtu,
                    Num = 1,
                },
            });
            return Wait(x => x is LanAv { Video: true } packet && packet.FrameIndex == id, 80);
        });
        uint Client(bool on, int size) =>
            Send(new()
            {
                Command = SenkushaPayload.Types.Command.ClientMtuCommand,
                ClientMtuCommand = new()
                {
                    Id = on ? 1u : 2u,
                    State = on,
                    MtuReq = (uint)size,
                    MtuDown = (uint)down,
                },
            });
        Client(true, down);
        Expect(x => x is TakionMessage { SenkushaPayload.ClientMtuCommand.Id: 1 });
        int up = Measure(down, mtu => Ping(transport, mtu));
        uint last = Client(false, up);
        Expect(x => x is uint n && n == last);
        transport.SendMessage(MediaMessages.Disconnect.ToArray(), 1);
        return (down, up, (int)(elapsed / count));
    }

    private bool Ping(LanTakion transport, int mtu)
    {
        var bytes = new byte[mtu - 28];
        bytes[0] = 3;
        int index = ping++;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(5), (uint)(index << 21 | 0x1ffc00));
        bytes[9] = 255;
        RandomNumberGenerator.Fill(bytes.AsSpan(22, 4));
        transport.SendRaw(bytes);
        return Wait(x => x is LanAv { Video: false, FrameIndex: 0 } packet && packet.UnitIndex == index && packet.Data.Length >= 8 && packet.Data.AsSpan(4, 4).SequenceEqual(bytes.AsSpan(22, 4)), 100);
    }

    private static int Measure(int maximum, Func<int, bool> test)
    {
        int low = 576,
            high = maximum,
            size = maximum;
        while (low < high)
        {
            if (test(size) || test(size) || test(size))
                low = size;
            else
                high = size - 1;
            size = (low + high + 1) / 2;
        }
        return low;
    }

    private void Expect(Func<object, bool> predicate)
    {
        if (!Wait(predicate, 1000))
            throw new TimeoutException("网络探测应答超时。");
    }

    private bool Wait(Func<object, bool> predicate, int timeout)
    {
        long end = Environment.TickCount64 + timeout;
        while (timeout > 0 && replies.TryTake(out var item, timeout, token))
        {
            if (item is false)
                throw new IOException("网络探测连接已断开。");
            if (predicate(item))
                return true;
            timeout = (int)(end - Environment.TickCount64);
        }
        return false;
    }
}
