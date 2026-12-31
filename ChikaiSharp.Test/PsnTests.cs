using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class PsnTests
{
    private static byte[] Range(int start) =>
        Enumerable.Range(start, 16).Select(i => (byte)i).ToArray();

    [TestMethod]
    public void CandidatesKeepDistinctEndpointsInOfferOrder()
    {
        var candidates = JsonSerializer.Deserialize<JsonElement>("""
            [{"type":"LOCAL","addr":"192.0.2.2","port":9303},
             {"type":"STUN","addr":"192.0.2.1","port":28438},
             {"type":"STATIC","addr":"192.0.2.1","port":9303}]
            """);
        CollectionAssert.AreEqual(new[] { "LOCAL", "STUN", "STATIC" }, PsnPunch.Candidates(candidates).Select(c => c.Type).ToArray());
    }

    [TestMethod]
    public void CandidatesKeepFirstTypeForDuplicateEndpoint()
    {
        var candidates = JsonSerializer.Deserialize<JsonElement>("""
            [{"type":"STUN","addr":"192.0.2.1","port":9303},
             {"type":"STATIC","addr":"192.0.2.1","port":9303},
             {"type":"DERIVED","addr":"192.0.2.1","port":9304}]
            """);
        CollectionAssert.AreEqual(new[] { "STUN", "DERIVED" }, PsnPunch.Candidates(candidates).Select(c => c.Type).ToArray());
    }

    [TestMethod]
    public void ValidateCandidateIdentityAndStunTransaction()
    {
        var source = new PsnIdentity(0x1234, Enumerable.Repeat((byte)1, 20).ToArray());
        var dest = new PsnIdentity(0x5678, Enumerable.Repeat((byte)2, 20).ToArray());
        byte[] nonce = [1, 2, 3, 4, 5];
        var ep = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 0x2345);
        var packet = PsnPunch.Packet(source, dest, nonce, ep);
        Assert.IsTrue(PsnPunch.Valid(packet, source, dest, nonce));
        Assert.AreEqual("D234547931710000", Convert.ToHexString(packet.AsSpan(80)));
        Assert.IsFalse(PsnPunch.Valid(packet, dest, source, nonce));
        Assert.IsFalse(PsnPunch.Valid(packet.AsSpan(0, 87), source, dest, nonce));
        packet[75] ^= 1;
        Assert.IsFalse(PsnPunch.Valid(packet, source, dest, nonce));
        var request = PsnPunch.StunRequest();
        var reply = Convert.FromHexString("0101000C2112A4420000000000000000000000000020000800010257E112A643");
        request.AsSpan(8).CopyTo(reply.AsSpan(8));
        Assert.AreEqual(ep, PsnPunch.StunResponse(reply, request));
        reply[8] ^= 1;
        Assert.IsNull(PsnPunch.StunResponse(reply, request));
        reply[8] ^= 1;
        reply[23] = 12;
        Assert.IsNull(PsnPunch.StunResponse(reply, request));
        const string offer = """
            {"action":"OFFER","connRequest":{"localPeerAddr":,"candidate":[
              {"type":"STATIC","addr":"192.0.2.1","port":9029},
              {"type":"STUN","addr":"127.0.0.1","port":123}]}}
            """;
        var body = PsnPunch.ParsePayload(PsnPunch.Prefix + offer);
        Assert.AreEqual(ep, PsnPunch.Candidates(body.GetProperty("connRequest").GetProperty("candidate")).Single().Address);
        Assert.IsFalse(PsnPunch.Sony(new Uri("https://playstation.net.example.org/")));
        foreach (int length in new[] { 16, 18 })
        {
            var data = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
            var value = Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToBase64String(data)));
            CollectionAssert.AreEqual(Range(0), PsnPunch.DecodeCustom(value));
        }
        Assert.AreEqual("PS5", PsnPunch.Model(JsonSerializer.SerializeToElement(new
        {
            platform = "PROSPERO"
        })));
        Assert.AreEqual("PS4", PsnPunch.Model(JsonSerializer.SerializeToElement(new
        {
            platform = "ORBIS"
        })));
        Assert.AreEqual("unknown", PsnPunch.Model(JsonSerializer.SerializeToElement(new
        {
            platform = "other"
        })));
    }

    [TestMethod]
    public async Task PushEventsRespectOrderAndSessionIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using var session = new PsnPunch("synthetic", 1);
        void Push(string sessionId, string action, int reqId)
        {
            var payload =
                PsnPunch.Prefix
                + JsonSerializer.Serialize(new
                {
                    action,
                    reqId,
                    error = 0,
                });
            var item = JsonSerializer.SerializeToElement(new
            {
                dataType = "psn:sessionManager:sys:rps:sessionMessage:created",
                body = new
                {
                    data = new
                    {
                        sessionId,
                        sessionMessage = new
                        {
                            channel = "remote_play:1",
                            payload
                        },
                    },
                },
            });
            Assert.IsTrue(session.Notifications.TryWrite(item));
        }
        // The offline instance has no live session and therefore never sends DELETE.
        Push(Guid.NewGuid().ToString(), "TERMINATE", 1);
        Push("", "ACCEPT", 2);
        Push("", "RESULT", 1);
        var result = await session.WaitAsync("RESULT", timeout.Token, 1);
        var accept = await session.WaitAsync("ACCEPT", timeout.Token, 2);
        Assert.AreEqual(1, result.GetProperty("reqId").GetInt32());
        Assert.AreEqual(2, accept.GetProperty("reqId").GetInt32());
    }

    [TestMethod]
    public async Task BidirectionalCandidatePairingUsesLoopback()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var left = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var right = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var a = new PsnBinding(left.Client, (IPEndPoint)left.Client.LocalEndPoint!, null);
        var b = new PsnBinding(right.Client, (IPEndPoint)right.Client.LocalEndPoint!, null);
        var first = new PsnIdentity(1, new byte[20]);
        var second = new PsnIdentity(2, Enumerable.Repeat((byte)1, 20).ToArray());
        await Task.WhenAll(PsnPunch.PairAsync(a, [new PsnEndpoint("LOCAL", b.Local)], first, second, deadline.Token), PsnPunch.PairAsync(b, [new PsnEndpoint("LOCAL", a.Local)], second, first, deadline.Token));
        Assert.AreEqual(b.Local, left.Client.RemoteEndPoint);
        Assert.AreEqual(a.Local, right.Client.RemoteEndPoint);
    }

    [TestMethod]
    public void RudpRejectsMalformedChainsAndOnlyRetiresLiveAcks()
    {
        byte[] chain = PsnRudp.Session(0xffff, 0x1234, [0x41]);
        Assert.AreEqual("C00C244F244F2030FFFF1234C00B244F244F0230FFFF41", Convert.ToHexString(chain));
        Assert.IsTrue(PsnRudp.Decode(chain) is [{ Kind: 0x20 }, { Kind: 2, Seq: 0xffff }]);
        Assert.AreEqual((ushort)0, PsnRudp.After(0xffff));
        Assert.IsNull(PsnRudp.Decode(chain.AsSpan(0, chain.Length - 1)));
        chain[2] ^= 1;
        Assert.IsNull(PsnRudp.Decode(chain));
        Assert.IsTrue(PsnRudp.Decode(Convert.FromHexString("C008244F244FC000")) is [{ Kind: 0xc0 }]);
        Queue<PendingRudpPacket> window = new();
        foreach (ushort seq in new ushort[] { 65535, 0, 1 })
            window.Enqueue(new(seq, []));
        PsnRudp.Retire(window, 2);
        PsnRudp.Retire(window, 65534);
        Assert.AreEqual(3, window.Count);
        PsnRudp.Retire(window, 0);
        Assert.AreEqual((ushort)1, window.Single().Ack);
        byte[] heartbeat = [0, 0, 0, 0, 0, 0xfe, 0, 0];
        foreach (var (kind, offset) in new[] { (2, 2), (0x12, 8), (0x26, 6), (0x36, 2) })
        {
            var frame = new PsnRudp.Frame((byte)kind, [.. new byte[offset], .. heartbeat]);
            CollectionAssert.AreEqual(heartbeat, PsnRudp.ControlFrame(frame));
            frame.Data[offset + 3]++;
            Assert.IsNull(PsnRudp.ControlFrame(frame));
        }
    }

    [TestMethod]
    [DataRow(1000100, "ED6F8F5EA47368D1E42E2D5189C922A5")]
    [DataRow(1000, "090090D48952FCFC209651B27F3E224D")]
    public async Task RemoteRegistrationVectors(int target, string expected)
    {
        using var aes = Aes.Create();
        bool ps5 = target == 1000100;
        var inputs = new PsnRegistrationContext(IPAddress.Loopback, Range(0), Range(16), Range(32));
        var request = ConsoleRegistration.Request(target, new byte[8], null, 0, Range(0), aes, inputs);
        Assert.AreEqual(expected, Convert.ToHexString(aes.Key));
        int start = request.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
        Assert.IsTrue(request.AsSpan(0, start).IndexOf("HOST: 127.0.0.1\r\n"u8) >= 0);
        Assert.AreEqual(ps5 ? 0x83 : 0x88, (int)request[start + 0x191]);
        Assert.AreEqual(ps5 ? 0x49 : 0x71, (int)request[start + 0xc7]);
        string model = ps5 ? "PS5" : "PS4";
        var clear = Encoding.ASCII.GetBytes($"{model}-Mac: 010203040506\r\n{model}-RegistKey: 4142\r\n" + "RP-Key: 000102030405060708090a0b0c0d0e0f\r\n");
        var body = aes.EncryptCfb(clear, aes.IV, PaddingMode.Zeros, 128)[..clear.Length];
        using var stream = new MemoryStream([.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n"), .. body,]);
        var result = await ConsoleRegistration.Response(stream, aes, target, default);
        Assert.AreEqual("", result.Pin);
        Assert.AreEqual(target, result.Target);
        CollectionAssert.AreEqual(Range(0), result.Key);
        Assert.IsTrue(result.RegKey is [65, 66, 0, ..]);
    }

    [TestMethod]
    public async Task RudpSessionSwitchHandlesWrappedAndReorderedMessages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(peer.Client.LocalEndPoint!);
        using var remote = new PsnRudp(socket, true, new byte[8], new byte[16], new byte[16], new byte[16]);
        var address = (IPEndPoint)socket.LocalEndPoint!;
        async Task<byte[]> Receive(byte kind)
        {
            var result = await peer.ReceiveAsync(token);
            Assert.AreEqual(address, result.RemoteEndPoint);
            Assert.AreEqual(kind, result.Buffer[6]);
            return result.Buffer;
        }
        async Task Reply(ushort kind, ushort seq, byte[] body) =>
            await peer.SendAsync(PsnRudp.Packet(kind, seq, body), address, token);
        async Task Handshake()
        {
            await Receive(0x80);
            await Reply(0xd030, 1, [0, 0, 0, 0, 0, 0, 11, 22]);
            var cookie = await Receive(0x90);
            Assert.IsTrue(cookie.AsSpan().EndsWith(new byte[] { 11, 22 }));
            await Reply(0xa030, 2, []);
        }
        remote.Move(PsnRudp.Phase.New, PsnRudp.Phase.Registered);
        int waits = 0;
        var opening = remote.OpenAsync("0123456789abcdef"u8.ToArray(), () => waits++, token);
        await Handshake();
        await Receive(0x20);
        await Reply(0x0230, 3, "HTTP/1.1 403 Busy\r\nRP-Application-Reason: 80108b10\r\n\r\n"u8.ToArray());
        await Receive(0x24);
        await Reply(0xc030, 4, []);
        await Handshake();
        var request = await Receive(0x20);
        Assert.IsTrue(request.AsSpan().IndexOf("GET /sie/ps5/rp/sess/init"u8) >= 0);
        await Reply(0x0230, 3, "HTTP/1.1 200 OK\r\nRP-Nonce: AAECAwQFBgcICQoLDA0ODw==\r\n\r\n"u8.ToArray());
        await Receive(0x24);
        await Reply(0xc030, 4, []);
        var session = await opening;
        Assert.AreEqual(1, waits);
        CollectionAssert.AreEqual(Range(0), session.Nonce);
        using var control = new ControlChannel(session.Address);
        remote.Attach(control);
        var ctrl = control.OpenAsync([1], new byte[512]);
        await Handshake();
        await Receive(0x20);
        await Reply(0x0230, 65534, "HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
        await Receive(0x24);
        await ctrl;
        Assert.AreNotEqual(ControlChannel.Decision.LoggedIn, control.Message(5, [1]));
        Assert.AreEqual(ControlChannel.Decision.LoggedIn, control.Message(5, [0]));
        Assert.AreEqual(ControlChannel.Decision.Invalid, control.Message(0x33, [0]));
        Assert.AreEqual(ControlChannel.Decision.Ready, control.Message(0x33, "\0abcdefghijklmnopqrstuvwxyz"u8));
        Assert.AreEqual(ControlChannel.Decision.Ignore, control.Message(0x33, "\0abcdefghijklmnopqrstuvwxyz"u8));
        var switching = Task.Run(() => remote.Switch(token), token);
        var command = await Receive(2);
        Assert.AreEqual((ushort)13, ReadUInt16BigEndian(command.AsSpan(14)));
        await Reply(0x0230, 0, [0, 0, 0, 0, 0, 0x34, 0, 0]);
        await Reply(0x0230, 65535, [0, 0, 0, 0, 0, 0xfe, 0, 0]);
        var buffer = new byte[512];
        Assert.AreEqual(8, await remote.ReceiveAsync(buffer, token));
        Assert.AreEqual((byte)0xfe, buffer[5]);
        Assert.AreEqual(8, await remote.ReceiveAsync(buffer, token));
        Assert.AreEqual((byte)0x34, buffer[5]);
        Assert.AreEqual(ControlChannel.Decision.Switch, control.Message(0x34, []));
        await switching;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var read = remote.ReceiveAsync(buffer, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => read);
        Assert.IsFalse(token.IsCancellationRequested);
    }
}