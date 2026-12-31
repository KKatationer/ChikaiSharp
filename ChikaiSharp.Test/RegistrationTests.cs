using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

[TestClass]
[DoNotParallelize]
public sealed class RegistrationTests
{
    private static readonly byte[] Account = [0, 1, 2, 3, 4, 5, 6, 7];
    private static readonly IPEndPoint Endpoint = new IPEndPoint(IPAddress.Loopback, 9295);
    private const uint Pin = 12345678;

    [TestMethod]
    [DataRow(1000100, "3d11bcab71809d688f01f2c49e5ae3d55122703f68d95f1827f07f740e818644")]
    [DataRow(1000, "43a8b4a8b94a9d9fdb68238c9197516c88507ece8648e2e9de1cedca01fbf597")]
    [DataRow(900, "000753df42ea2b4112fa03dd516567999b80abff3160a0adf46ff634d2e40975")]
    [DataRow(800, "341ea0ddbb6ff6de3964618915fc7202a68646b1fb9367321177b56685cb45df")]
    public void RequestMatchesIndependentVector(int target, string expected)
    {
        using var aes = Aes.Create();
        byte[] nonce = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var request = ConsoleRegistration.Request(target, Account, Online(target), Pin, nonce, aes);
        Assert.AreEqual(expected, Convert.ToHexStringLower(SHA256.HashData(request)));
    }

    private static string? Online(int target) => target == 800 ? "TestUser" : null;

    [TestMethod]
    [DataRow("")]
    [DataRow("Test\r\nExtra: 1")]
    [DataRow("01234567890123456")]
    public async Task RejectInvalidOnlineId(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ConsoleRegistration.RegisterAsync("127.0.0.1", 800, Account, id, Pin, default));
    }

    [TestMethod]
    public async Task BroadcastRejectsWrongPortAndModel()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var peer = new UdpClient(Endpoint);
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var search = ConsoleRegistration.DiscoverAsync(Endpoint, true, true, token);
        var probe = await peer.ReceiveAsync(token);
        CollectionAssert.AreEqual("SRC3\0"u8.ToArray(), probe.Buffer);
        await other.SendAsync("RES3"u8.ToArray(), probe.RemoteEndPoint, token);
        await peer.SendAsync("RES2"u8.ToArray(), probe.RemoteEndPoint, token);
        await Task.Delay(150, token);
        Assert.IsFalse(search.IsCompleted);
        await peer.SendAsync("RES3"u8.ToArray(), probe.RemoteEndPoint, token);
        Assert.AreEqual(Endpoint, await search);
    }

    public static IEnumerable<object[]> Scenarios()
    {
        foreach (int target in new[] { 1000100, 1000, 900, 800 })
            foreach (
                var scenario in new[]
                {
                "success",
                "denied",
                "oversize",
                "invalidMac",
                "cancel",
                "timeout",
                }
            )
                yield return [target, scenario];
    }

    [TestMethod]
    [DynamicData(nameof(Scenarios))]
    public async Task LoopbackRegistration(int target, string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var cancel = new CancellationTokenSource();
        using var udp = new UdpClient(Endpoint);
        using var tcp = new TcpListener(Endpoint);
        tcp.Start();
        var token = deadline.Token;
        bool ps5 = target == 1000100;
        int version = ps5 ? 3 : 2;
        var registration = ConsoleRegistration.RegisterAsync(
            "127.0.0.1",
            target,
            Account,
            Online(target),
            Pin,
            cancel.Token);
        var probe = await udp.ReceiveAsync(token);
        Assert.AreEqual($"SRC{version}\0", Encoding.ASCII.GetString(probe.Buffer));
        if (scenario is "cancel" or "timeout")
        {
            if (scenario == "cancel")
                cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => registration.WaitAsync(token));
            Assert.IsFalse(token.IsCancellationRequested);
            return;
        }
        await udp.SendAsync(Encoding.ASCII.GetBytes($"RES{version}\0"), probe.RemoteEndPoint, token);
        using var peer = await tcp.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        using var aes = Aes.Create();
        var wire = new byte[
            ConsoleRegistration
                .Request(target, Account, Online(target), Pin, new byte[16], aes)
                .Length
        ];
        await stream.ReadExactlyAsync(wire, token);
        var nonce = ReadNonce(wire, target);
        CollectionAssert.AreEqual(ConsoleRegistration.Request(target, Account, Online(target), Pin, nonce, aes), wire);
        var model = ps5 ? "PS5" : "PS4";
        var mac = scenario == "invalidMac" ? "01" : "010203040506";
        var plain = Encoding.ASCII.GetBytes($"{model}-Mac: {mac}\r\n{model}-Nickname: Test\r\n{model}-RegistKey: 6162\r\n" + "RP-Key: 000102030405060708090a0b0c0d0e0f\r\nRP-KeyType: 0x10\r\n");
        var header = Encoding.ASCII.GetBytes(scenario switch
        {
            "denied" => "HTTP/1.1 403 Denied\r\n\r\n",
            "oversize" => "HTTP/1.1 200 OK\r\nContent-Length: 999999\r\n\r\n",
            _ => $"HTTP/1.1 200 OK\r\nContent-Length: {plain.Length}\r\n\r\n",
        });
        await stream.WriteAsync(header.AsMemory(0, 10), token);
        await stream.WriteAsync(header.AsMemory(10), token);
        if (scenario is "success" or "invalidMac")
        {
            var encrypted = aes.EncryptCfb(plain, aes.IV, PaddingMode.Zeros, 128);
            await stream.WriteAsync(encrypted.AsMemory(0, plain.Length), token);
        }
        if (scenario != "success")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => registration.WaitAsync(token));
            return;
        }
        var result = await registration.WaitAsync(token);
        Assert.AreEqual(target, result.Target);
        Assert.AreEqual("", result.Pin);
        Assert.AreEqual("Test", result.Name);
        Assert.AreEqual(16u, result.KeyType);
        Assert.AreEqual("010203040506", Convert.ToHexString(result.Mac));
        Assert.AreEqual("61620000000000000000000000000000", Convert.ToHexString(result.RegKey));
        Assert.AreEqual("000102030405060708090A0B0C0D0E0F", Convert.ToHexString(result.Key));
    }

    private static byte[] ReadNonce(byte[] wire, int target)
    {
        int start = wire.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
        var mask = Convert.FromHexString(target switch
        {
            < 1000 => "e1ec9c3addbd0885fc0e1d789032c004",
            1000100 => "a83761b527fc076e62433aa701958a85",
            _ => "5febfef891b04246a625a87a6bcc4958",
        });
        var nonce = new byte[16];
        for (int i = 0; i < nonce.Length; i++)
        {
            int offset = i < 8 ? 401 : 191;
            nonce[i] =
                target < 1000
                    ? unchecked((byte)((wire[start + 284 + i] ^ mask[i]) + i + 41))
                    : unchecked(
                        (byte)(
                            (wire[start + offset + i] - i - (target == 1000100 ? -45 : 41))
                            ^ mask[i]
                        )
                    );
        }
        return nonce;
    }
}
