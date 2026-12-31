using ChikaiSharp.Models;
using ChikaiSharp.Services;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Decision = ChikaiSharp.Services.ControlChannel.Decision;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class SessionChecks
{
    private const string Success = "HTTP/1.1 200 OK\r\nrP-NoNcE: AAECAwQFBgcICQoLDA0ODw==\r\n\r\n";

    private const string Version =
        "HTTP/1.1 400 Bad\r\nRP-Application-Reason: 80108b11\r\nRP-Version: ";

    [TestMethod]
    public async Task DeviceOwnsOneSessionAndIgnoresEventsAfterDisconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var host = new ConsoleEntry("PS5", "127.0.0.1", "", "", true, true);
        var registration = new byte[16];
        "abcdef01"u8.CopyTo(registration);
        var key = new byte[16];
        var device = new ConsoleDevice(host, registration, key, _ => { }, () => Assert.Fail("Unexpected wake"));
        var opening = SessionRequest.OpenAsync(host.Address, true, registration, timeout.Token,
            ((IPEndPoint)listener.LocalEndpoint).Port, 3000);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await peer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Success), timeout.Token);
        var request = await opening;
        var session = device.Begin(timeout.Token);
        void Start()
        {
            session.StartNetwork(
                request,
                registration,
                key,
                true,
                new VideoSettings("720p", 60, 15000, "h264"),
                new SessionOptions("ask", false, true, 0.05f),
                (_, _) => { });
        }

        Start();
        try
        {
            var first = device.Session;
            Assert.IsNotNull(first);
            Assert.ThrowsExactly<InvalidOperationException>(Start);
            Assert.AreSame(first, device.Session);
            Assert.IsTrue(device.Accept(session, SessionEvent.Connected, null));
            Assert.IsTrue(device.Connected);
        }
        finally
        {
            await device.DisconnectAsync();
        }
        Assert.AreSame(session.StopAsync(), device.DisconnectAsync());
        Assert.IsTrue(session.Token.IsCancellationRequested);
        Assert.IsNull(session.Network);
        Assert.IsFalse(device.Accept(session, SessionEvent.Connected, null));
        Assert.IsFalse(device.Connected);
        Assert.IsNull(device.Session);
        Assert.AreEqual(HostPower.Ready, device.Power);
        Assert.AreEqual(-1, device.Standby());
        var replacement = device.Begin(timeout.Token);
        try
        {
            Assert.IsFalse(device.Accept(session, SessionEvent.Ended, null));
            Assert.AreSame(replacement, device.Current);
            Assert.IsFalse(replacement.Startup.IsCompleted);
        }
        finally
        {
            await device.DisconnectAsync();
        }
        Assert.IsTrue(replacement.Startup.IsCanceled);
    }

    [TestMethod]
    public async Task StoppingBeforeVideoHeaderRejectsLateFramesAndAllowsAnotherSession()
    {
        var failures = new List<string>();
        await using var session = new StreamingSession(CancellationToken.None);
        Assert.IsNull(session.Video);
        session.StartVideo(
            1,
            60,
            false,
            (_, _) => Assert.Fail("Unexpected resize"),
            () => Assert.Fail("Unexpected presentation"),
            failures.Add);
        var video = session.Video;
        Assert.IsNotNull(video);
        var stop = session.StopAsync();
        var decoderStop = video.StopAsync();
        Assert.AreSame(decoderStop, video.StopAsync());
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(decoderStop.IsCompletedSuccessfully);
        Assert.IsNull(session.Video);
        var late = video.Callback([1], 0, 0, 0);
        Assert.IsFalse(late.Accepted);
        Assert.IsNull(late.Failure);
        var malformed = video.Callback([], 0, 0, 0);
        Assert.IsFalse(malformed.Accepted);
        Assert.IsNull(malformed.Failure);
        Assert.AreEqual(0, video.Pending);
        Assert.AreEqual(0, failures.Count);

        await using var next = new StreamingSession(CancellationToken.None);
        next.StartVideo(1, 60, false, (_, _) => { }, () => { }, failures.Add);
        Assert.IsNotNull(next.Video);
        Assert.AreNotSame(video.Receiver, next.Video.Receiver);
        await next.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task RejectedVideoKeepsFirstFailureWithoutRepeatedNotifications()
    {
        var failures = new List<string>();
        await using var video = new WindowsVideoSession(
            1,
            60,
            false,
            (_, _) => Assert.Fail("Unexpected resize"),
            () => Assert.Fail("Unexpected presentation"),
            failures.Add);

        var invalid = video.Callback([1], 1920, 0, 1);
        Assert.IsFalse(invalid.Accepted);
        Assert.IsNotNull(invalid.Failure);
        StringAssert.Contains(invalid.Failure, "1920×0");
        var next = video.Callback([1], 0, 0, 1);
        Assert.IsFalse(next.Accepted);
        Assert.AreEqual(invalid.Failure, next.Failure);
        Assert.AreEqual(invalid.Failure, failures.Single());
        Assert.AreEqual(0, video.Pending);
        await video.StopAsync();
    }

    [TestMethod]
    public async Task CancelBeforeStartupReleasesPartialResources()
    {
        using var cancel = new CancellationTokenSource();
        await using var session = new StreamingSession(cancel.Token);
        session.CreateRemote("test", 1);
        cancel.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => session.CreateRemote("test", 1));

        var stopping = session.StopAsync();
        Assert.AreSame(stopping, session.StopAsync());
        await stopping;
        Assert.IsNull(session.Remote);
        Assert.IsTrue(session.Startup.IsCanceled);
        Assert.IsFalse(session.TryReportStartup(SessionEvent.Connected, null));
    }

    [TestMethod]
    public async Task StartupIgnoresProgressAndKeepsTheFirstOutcome()
    {
        await using var session = new StreamingSession(CancellationToken.None);
        Assert.IsFalse(session.TryReportStartup(SessionEvent.ConnectingData, null));
        Assert.IsFalse(session.TryReportStartup(SessionEvent.AudioReady, null));
        Assert.IsFalse(session.Startup.IsCompleted);

        Assert.IsTrue(session.TryReportStartup(SessionEvent.StartFailed, "控制连接未就绪"));
        Assert.IsFalse(session.TryReportStartup(SessionEvent.Ended, "连接结束"));
        await session.StopAsync();
        var result = await session.Startup;
        Assert.AreEqual(SessionEvent.StartFailed, result.Kind);
        Assert.AreEqual("控制连接未就绪", result.Detail);
    }

    [TestMethod]
    public async Task PinPromptEndsAutomaticStartupWithoutSuppressingConnection()
    {
        await using var session = new StreamingSession(CancellationToken.None);
        Assert.IsTrue(session.TryReportStartup(SessionEvent.Pin, null));
        Assert.IsFalse(session.TryReportStartup(SessionEvent.Pin, "incorrect"));
        Assert.IsFalse(session.TryReportStartup(SessionEvent.Connected, null));
        Assert.AreEqual(SessionEvent.Pin, (await session.Startup).Kind);
    }

    [TestMethod]
    public async Task SessionNegotiationAndControlLoopback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var registration = new byte[16];
        "abcdef01"u8.CopyTo(registration);
        Task<SessionRequest> Start(bool ps5, CancellationToken cancel, int ms = 3000) =>
            SessionRequest.OpenAsync("127.0.0.1", ps5, registration, cancel, port, ms);

        async Task Reply(string response, string path = "/sie/ps5/rp/sess/init", string version = "1.0")
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            string expected =
                $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n"
                + "User-Agent: remoteplay Windows\r\nConnection: close\r\nContent-Length: 0\r\n"
                + $"RP-Registkey: 6162636465663031\r\nRp-Version: {version}\r\n\r\n";
            byte[] bytes = new byte[expected.Length];
            await stream.ReadExactlyAsync(bytes, token);
            if (Encoding.ASCII.GetString(bytes) != expected)
                throw new InvalidDataException("Session request bytes differ");
            if (response.Length == 0)
                return;
            var answer = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(answer.AsMemory(0, 10), token);
            await stream.WriteAsync(answer.AsMemory(10), token);
        }

        var ps5 = Start(true, token);
        await Reply(Success);
        var result = await ps5;
        if (
            result.Target != 1000100
            || result.Address != "127.0.0.1"
            || !result.Nonce.SequenceEqual(Enumerable.Range(0, 16).Select(n => (byte)n))
        )
            throw new InvalidDataException("Invalid negotiated PS5 state");
        var ps4 = Start(false, token);
        await Reply(Version + "5.0\r\n\r\n", "/sie/ps4/rp/sess/init", "10.0");
        await Reply(Version + "8.0\r\n\r\n", "/sce/rp/session", "9.0");
        await Reply(Success, "/sce/rp/session", "8.0");
        if ((await ps4).Target != 800)
            throw new InvalidDataException("PS4 negotiation failed");
        Console.WriteLine("PASS LAN PS5 and PS4 10.0 -> 9.0 -> 8.0 request bytes and response");

        var loop = Start(false, token);
        await Reply(Version + "9.0\r\n\r\n", "/sie/ps4/rp/sess/init", "10.0");
        await Reply(Version + "10.0\r\n\r\n", "/sce/rp/session", "9.0");
        await Expect<InvalidOperationException>(loop);
        var busy = Start(true, token);
        await Reply("HTTP/1.1 403 Busy\r\nRP-Application-Reason: 0x80108b10\r\n\r\n");
        await Expect<SessionBusyException>(busy);
        const string occupied = "HTTP/1.1 403 Busy\r\nRP-Application-Reason: 80108b10\r\n\r\n";
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SessionRequest> Reconnect(CancellationToken cancellation) => SessionRequest.OpenWhenAvailableAsync("127.0.0.1", true, registration, () => waiting.TrySetResult(), cancellation, port);

        var reconnect = Reconnect(token);
        await Reply(occupied);
        await waiting.Task.WaitAsync(token);
        Assert.IsFalse(reconnect.IsCompleted);
        await Reply(occupied);
        await Reply(Success);
        CollectionAssert.AreEqual(result.Nonce, (await reconnect).Nonce);

        waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var interrupted = Reconnect(stop.Token);
            await Reply(occupied);
            await waiting.Task.WaitAsync(token);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted);
        }

        waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = Reconnect(token);
        await Reply("HTTP/1.1 403 Rejected\r\nRP-Application-Reason: 80108b09\r\n\r\n");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => rejected);
        Assert.IsFalse(waiting.Task.IsCompleted);
        foreach (
            string malformed in new[]
            {
                "HTTP/1.1 200 OK\r\nRP-Nonce: AA==\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                "HTTP/1.1 200 OK\r\nRP-Nonce: a\r\nrp-nonce: b\r\n\r\n",
                new string('A', 8192),
            }
        )
        {
            var request = Start(true, token);
            await Reply(malformed);
            await Expect<InvalidDataException>(request);
        }
        var truncated = Start(true, token);
        await Reply("");
        await Expect<EndOfStreamException>(truncated);
        Console.WriteLine("PASS negotiation cycle, busy, missing/short/duplicate nonce, oversized and truncated reply");

        foreach (bool cancel in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            var request = Start(true, stop.Token, cancel ? 3000 : 500);
            using var peer = await listener.AcceptTcpClientAsync(token);
            byte[] buffer = new byte[512];
            var stream = peer.GetStream();
            if (await stream.ReadAsync(buffer, token) == 0)
                throw new EndOfStreamException();
            if (cancel)
            {
                stop.Cancel();
                await Expect<OperationCanceledException>(request);
            }
            else
                await Expect<TimeoutException>(request);
            while (await stream.ReadAsync(buffer, token) != 0)
            {
            }
        }
        Console.WriteLine("PASS cancellation, deadline and socket closure");
        CheckProtocol();
        CheckCommands();
        await CheckControl(listener, port, token);
        await CheckStartup(token);
        await CheckDatagrams(token);
    }

    [TestMethod]
    public async Task PsnRegistrationAndMediaHandoff()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var result = new PairedHost(
            Target: 1000100,
            Name: "PS5",
            Mac: [1, 2, 3, 4, 5, 6],
            RegKey: "1234567890abcdef"u8.ToArray(),
            Key: "abcdef1234567890"u8.ToArray(),
            KeyType: 0,
            Pin: "",
            Ssid: "",
            Bssid: "",
            ApKey: "",
            ApName: "");
        PsnSession.Validate(result, true, "010203040506");
        static void Reject(PairedHost value, bool ps5, string mac)
        {
            try
            {
                PsnSession.Validate(value, ps5, mac);
            }
            catch (InvalidDataException)
            {
                return;
            }
            throw new InvalidDataException("Invalid PSN registration accepted");
        }
        Reject(result, true, "010203040507");
        Reject(result, false, "");
        Reject(result with
        {
            Key = new byte[16]
        }, true, "");
        Reject(result with
        {
            Mac = []
        }, true, "");
        PsnSession.Validate(result with
        {
            Target = 1000
        }, false, "");

        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(peer.Client.LocalEndPoint!);
        var socketHandle = socket.SafeHandle;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        using (var udp = new DatagramTransport("not-a-lan-address"))
        {
            udp.Attach(socket);
            var probe = udp.Open(9297, true);
            bool refused = false;
            try
            {
                udp.Open(9296, true);
            }
            catch (InvalidOperationException)
            {
                refused = true;
            }
            if (!refused)
                throw new InvalidDataException("Concurrent PSN readers accepted");
            byte[] buffer = new byte[64];
            if (probe.Receive(buffer, 10) != DatagramTransport.Timeout)
                throw new InvalidDataException("Expected probe timeout");
            udp.Close(probe);
            await peer.SendAsync("media"u8.ToArray(), local, token);
            var media = udp.Open(9296, true);
            if (media.Receive(buffer, 1000) != 5 || !buffer.AsSpan(0, 5).SequenceEqual("media"u8))
                throw new InvalidDataException("Lost first PSN packet at probe handoff");
            media.Send("ready"u8);
            var reply = await peer.ReceiveAsync(token);
            if (
                !reply.RemoteEndPoint.Equals(local)
                || !reply.Buffer.AsSpan().SequenceEqual("ready"u8)
            )
                throw new InvalidDataException("PSN media changed NAT mapping");
            var waiting = Task.Run(() => media.Receive(buffer, 5000), token);
            await Task.Delay(40, token);
            media.Cancel();
            if (await waiting.WaitAsync(TimeSpan.FromSeconds(1), token) != DatagramTransport.Canceled)
                throw new InvalidDataException("PSN media cancel failed");
            udp.Close(media);
        }
        if (!socketHandle.IsClosed)
            throw new InvalidDataException("PSN socket leaked");
        Console.WriteLine("PASS PSN registration identity, UDP probe/media handoff, first datagram, source port, cancel and disposal");
    }

    [TestMethod]
    public void CongestionLimitsOnlyTheReportedLoss()
    {
        using var udp = new DatagramTransport("127.0.0.1");
        var media = udp.Open(9296, false);
        udp.Stats.Video(78, 20);
        udp.Stats.Audio(65535, 2);
        if (
            udp.Stats.Complete(0.05f) != new CongestionStats.Report(95, 5, 0.2)
            || udp.Stats.LastLoss != 0.2
        )
            throw new InvalidDataException("UDP congestion counters or UI loss mismatch");
        udp.Close(media);
        var stats = new CongestionStats();
        stats.Video(70, 20);
        stats.Audio(65532, 4);
        stats.Audio(2, 4);
        stats.Audio(0, 2);
        stats.Audio(2, 4);
        var capped = stats.Complete(0.05);
        if (capped.Received != 95 || capped.Lost != 5 || stats.LastLoss != 0.2)
            throw new InvalidDataException("Wrong measured versus capped loss");
        stats.Audio(5, 1); // Previous interval.
        stats.Audio(7, 2);
        if (stats.Complete(1) != new CongestionStats.Report(2, 1, 1d / 3))
            throw new InvalidDataException("Audio sequence baseline not retained");
        if (stats.Complete(1) != default || stats.LastLoss != 0)
            throw new InvalidDataException("Empty interval retained stale loss");
        stats.Video(0, 16);
        if (stats.Complete(0) != new CongestionStats.Report(16, 0, 1))
            throw new InvalidDataException("Zero reporting limit hid measured loss");
        Parallel.For(0, 256, _ => stats.Video(256, 256));
        if (
            stats.Complete(1) != new CongestionStats.Report(32768, 32767, 0.5)
            || stats.Reports != 5
        )
            throw new InvalidDataException("Concurrent report or 16-bit scaling mismatch");
        Console.WriteLine("PASS congestion: audio wrap, reordering, duplicates, interval reset, clamp and scaling");
    }

    private static async Task CheckDatagrams(CancellationToken token)
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var channel = new DatagramChannel((IPEndPoint)peer.Client.LocalEndPoint!, true);
        using var guard = token.Register(channel.Cancel);
        byte[] data = [1, 2, 3, 4];
        if (channel.Send(data) != data.Length)
            throw new IOException("UDP send failed");
        var request = await peer.ReceiveAsync(token);
        if (!request.Buffer.SequenceEqual(data))
            throw new InvalidDataException("UDP bytes differ");
        var buffer = new byte[16];
        if (channel.Receive(buffer, 10) != DatagramTransport.Timeout)
            throw new InvalidDataException("Missing UDP timeout");
        await peer.SendAsync(data, request.RemoteEndPoint, token);
        await peer.SendAsync(data.AsMemory(1), request.RemoteEndPoint, token);
        if (
            channel.Receive(buffer, 1000) != 4
            || !buffer.AsSpan(0, 4).SequenceEqual(data)
            || channel.Receive(buffer, 1000) != 3
            || !buffer.AsSpan(0, 3).SequenceEqual(data.AsSpan(1))
            || channel.Received != 2
            || channel.Sent != 1
        )
            throw new InvalidDataException("UDP datagram boundary or counters differ");
        await peer.SendAsync(data, request.RemoteEndPoint, token);
        try
        {
            channel.Receive(buffer.AsSpan(0, 2), 1000);
            throw new InvalidDataException("Truncated UDP accepted");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { }
        if (channel.Receive(buffer, 0) != DatagramTransport.Timeout)
            throw new InvalidDataException("Unexpected UDP packet after truncation");
        var waiting = Task.Run(() => channel.Receive(buffer, Timeout.Infinite));
        channel.Cancel();
        if (await waiting.WaitAsync(token) != DatagramTransport.Canceled)
            throw new InvalidDataException("UDP cancel failed");
        Console.WriteLine("PASS UDP send, timeout, pending read, datagram boundaries, truncation and cancel");
    }

    private static void CheckCommands()
    {
        static void Check(int command, byte flags, byte index, int expectedType, string expectedPayload)
        {
            Span<byte> output = stackalloc byte[16];
            int result = ControlProtocol.Write(
                (ControlProtocol.Command)command,
                (ControlProtocol.Features)flags,
                index,
                output,
                out int type,
                out int length);
            if (
                type != expectedType
                || result != (expectedType == 0 ? 0 : 1)
                || length is < 0 or > 16
                || Convert.ToHexString(output[..length]) != expectedPayload
            )
                throw new InvalidDataException($"Wrong command {command}, flags {flags}, index {index}");
        }
        for (byte flags = 0; flags < 4; flags++)
        {
            byte i = 0;
            if ((flags & 1) != 0)
            {
                Check(0, flags, i++, 0x13, "004000");
                Check(0, flags, i++, 0x11, "A0AB51BDD17E0000FFFFFFFFFF000000");
            }
            if ((flags & 2) != 0)
            {
                Check(0, flags, i++, 0x0d, "00000001000005AE0000000000000000");
                Check(0, flags, i++, 0x20, "01");
            }
            Check(0, flags, i++, 0x36, "00010159");
            Check(0, flags, i++, 0x36, "00010159");
            Check(0, flags, i++, 0x910, "00000000");
            Check(0, flags, i, 0, "");
        }
        Check(1, 0, 0, 0x14, "00FF0000000000000000000000000000");
        Check(2, 0, 0, 0x50, "");
        Check(3, 0, 0, 0x30, "0000");
        Check(4, 0, 0, 0x36, "00010159");
        Check(5, 0, 0, 0x36, "00010059");
        Span<byte> small = stackalloc byte[1] { 0x55 };
        try
        {
            ControlProtocol.Write(
                ControlProtocol.Command.Home,
                ControlProtocol.Features.None,
                0,
                small,
                out _,
                out _);
            throw new InvalidDataException("Short control output accepted");
        }
        catch (ArgumentException) { }
        if (small[0] != 0x55)
            throw new InvalidDataException("Short control output modified");
        Console.WriteLine("PASS managed commands: four startup sequences, home, standby, mic and short buffer");
    }

    private static async Task CheckStartup(CancellationToken token)
    {
        static Task<bool> Wait(ControlChannel control) => Task.Run(control.AwaitReady);
        static void Prompt(ControlChannel control)
        {
            if (control.Message(4, []) != Decision.Prompt)
                throw new InvalidDataException("Missing PIN prompt");
            control.RequestPin(static (_, _) => { });
        }
        List<bool> prompts = [];
        using var login = new ControlChannel("127.0.0.1") { PromptPin = prompts.Add };
        var pending = Wait(login);
        Prompt(login);
        Prompt(login);
        if (pending.IsCompleted || !prompts.SequenceEqual(new[] { false }))
            throw new InvalidDataException("PIN wait or duplicate prompt failed");
        login.Queue(0x8004, "0000"u8);
        try
        {
            login.Queue(0x8004, "0000"u8);
            throw new InvalidDataException("Duplicate PIN accepted");
        }
        catch (InvalidOperationException) { }
        Prompt(login);
        login.Queue(0x8004, "0000"u8);
        if (
            !prompts.SequenceEqual(new[] { false, true })
            || !login.MarkReady()
            || !await pending.WaitAsync(token)
        )
            throw new InvalidDataException("Retry or ready transition failed");
        using var early = new ControlChannel("127.0.0.1");
        if (!early.MarkReady() || !await Wait(early).WaitAsync(token))
            throw new InvalidDataException("Lost ready notification");
        using var aborted = new ControlChannel("127.0.0.1");
        Prompt(aborted);
        var blocked = Wait(aborted);
        aborted.AbortWorker();
        if (await blocked.WaitAsync(token) || aborted.MarkReady())
            throw new InvalidDataException("Aborted startup resumed");
        Console.WriteLine("PASS managed startup, PIN wait, duplicate submission, retry, early ready and abort");
    }

    private static void CheckProtocol()
    {
        foreach (
            var (target, size, path, version) in new[]
            {
                (800, 58, "/sce/rp/session/ctrl", "8.0"),
                (900, 58, "/sce/rp/session/ctrl", "9.0"),
                (1000, 62, "/sie/ps4/rp/sess/ctrl", "10.0"),
                (1000100, 66, "/sie/ps5/rp/sess/ctrl", "1.0"),
            }
        )
        {
            var fields = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
            var wire = ControlProtocol.Request(IPAddress.Loopback, 9295, target, fields);
            var text = Encoding.ASCII.GetString(wire);
            if (
                !text.StartsWith($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:9295\r\n", StringComparison.Ordinal)
                || !text.Contains($"RP-Version: {version}\r\n")
                || !text.Contains("RP-Auth: AAECAwQFBgcICQoLDA0ODw==\r\n")
                || text.Contains("RP-StartBitrate:") != (size >= 62)
                || text.Contains("RP-StreamingType:") != (size == 66)
                || text.Contains("RP-PadProcNo: 3") != (size == 66)
                || !text.EndsWith("\r\n\r\n", StringComparison.Ordinal)
            )
                throw new InvalidDataException($"Bad control request for {target}");
        }
        var (server, restricted) = ControlProtocol.ParseResponse("HTTP/1.1 200 OK\r\nrp-server-type: AAECAwQFBgcICQoLDA0ODw==\r\nRP-Prohibit: 1\r\n\r\n"u8);
        if (!restricted || server is not { Length: 16 } || server[15] != 15)
            throw new InvalidDataException("Control server type or display restriction mismatch");
        foreach (
            string invalid in new[]
            {
                "HTTP/1.1 403 Bad\r\n\r\n",
                "HTTP/1.1 200 OK\r\nRP-Server-Type: AA==\r\n\r\n",
                "HTTP/1.1 200 OK\r\nRP-Prohibit: 0\r\nrp-prohibit: 1\r\n\r\n",
            }
        )
        {
            try
            {
                ControlProtocol.ParseResponse(Encoding.ASCII.GetBytes(invalid));
            }
            catch (InvalidDataException)
            {
                continue;
            }
            throw new InvalidDataException("Malformed control response accepted");
        }
        byte[] frames = [0, 0, 0, 2, 0x80, 4, 0, 0, 1, 2, 0, 0, 0, 0, 0, 0xfe, 0, 0];
        for (int n = 0; n < 10; n++)
            if (ControlProtocol.FrameSize(frames.AsSpan(0, n), out _) != 0)
                throw new InvalidDataException("Partial message dispatched");
        if (
            ControlProtocol.FrameSize(frames, out int first) != 10
            || first != 0x8004
            || ControlProtocol.FrameSize(frames.AsSpan(10), out int second) != 8
            || second != 0xfe
        )
            throw new InvalidDataException("Coalesced control frames misread");
        try
        {
            ControlProtocol.FrameSize([255, 255, 255, 255, 0, 0, 0, 0], out _);
        }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS control protocol versions, response validation, partial/coalesced and oversized frames");
            return;
        }
        throw new InvalidDataException("Oversized message accepted");
    }

    private static async Task CheckControl(TcpListener listener, int port, CancellationToken token)
    {
        byte[] request = "GET /control HTTP/1.1\r\n\r\n"u8.ToArray();
        byte[] response = new byte[512];
        using var control = new ControlChannel("127.0.0.1", port);
        using var guard = token.Register(control.Cancel);
        var opening = control.OpenAsync(request, response);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        byte[] actual = new byte[request.Length];
        await stream.ReadExactlyAsync(actual, token);
        if (!actual.SequenceEqual(request))
            throw new InvalidDataException("Control request mismatch");
        byte[] header = "HTTP/1.1 200 OK\r\n\r\n"u8.ToArray();
        byte[] first = [0, 0, 0, 0, 0, 0xfe, 0, 0];
        await stream.WriteAsync(header.AsMemory(0, 8), token);
        byte[] remainder = [.. header[8..], .. first];
        await stream.WriteAsync(remainder, token);
        var (end, used) = await opening;
        if (
            end != header.Length
            || !response.AsSpan(0, end).SequenceEqual(header)
            || !response.AsSpan(end, used - end).SequenceEqual(first.AsSpan(0, used - end))
        )
            throw new InvalidDataException("Control header boundary mismatch");

        // Pump must preserve the initial message even when it arrived with the HTTP response.
        await stream.WriteAsync(first, token);
        int messages = 0;
        var pump = Task.Run(() => control.Pump((step, packet) =>
        {
            if (
                step != TransportSession.Step.ControlReceive
                || !packet.SequenceEqual(new byte[] { 0, 0xfe })
            )
                throw new InvalidDataException("Bad incoming control message");
            messages++;
            return 0;
        }));
        if (control.Message(0xfe, []) != Decision.Heartbeat)
            throw new IOException("Control heartbeat failed");
        control.Send(0x1fe, []);
        var reply = new byte[8];
        await stream.ReadExactlyAsync(reply, token);
        if (!reply.SequenceEqual(new byte[] { 0, 0, 0, 0, 1, 0xfe, 0, 0 }))
            throw new InvalidDataException("Control framing mismatch");
        peer.Client.Shutdown(SocketShutdown.Send);
        await Expect<EndOfStreamException>(pump.WaitAsync(token));
        if (messages != 2)
            throw new InvalidDataException("Control bytes lost");
        CheckMessages(control);
        using var canceled = new ControlChannel("127.0.0.1", port);
        var pending = canceled.OpenAsync(request, response);
        using var silent = await listener.AcceptTcpClientAsync(token);
        await silent.GetStream().ReadExactlyAsync(actual, token);
        canceled.Cancel();
        await Expect<OperationCanceledException>(pending);
        if (await silent.GetStream().ReadAsync(response, token) != 0)
            throw new IOException("Canceled control socket still open");
        Console.WriteLine("PASS control header, first message, notification, heartbeat, EOF, PIN state and cancellation");
    }

    private static void CheckMessages(ControlChannel control)
    {
        void Check(int type, ReadOnlySpan<byte> payload, Decision expected)
        {
            var result = control.Message(type, payload);
            if (result != expected)
                throw new InvalidDataException($"Control {type:X}: expected {expected}, got {result}");
        }
        Check(5, [1], Decision.Ignore);
        Check(4, [], Decision.Prompt);
        Check(5, [1], Decision.Prompt);
        Check(5, [0], Decision.Ignore);
        Check(5, [1], Decision.Ignore);
        Check(5, [], Decision.Invalid);
        Check(0x33, [0x4a, 1], Decision.Invalid);
        Check(0x33, [0x4a, .. "abcdefghijklmnopqrstuvw!"u8], Decision.Invalid);
        Check(0x33, [0x4a, .. "abcdefghijklmnopqrstuvwx"u8], Decision.Ready);
        Check(0x33, [0x4a, .. "abcdefghijklmnopqrstuvwx"u8], Decision.Ignore);
        Check(4, [], Decision.Invalid);
        Check(1, [], Decision.Invalid);
        Check(0x16, [1], Decision.Invalid);
        Check(1, [1], Decision.Ignore);
        Check(0x16, [0, 0], Decision.Hide);
        Check(0x16, [0, 0], Decision.Ignore);
        Check(1, [0], Decision.Ignore);
        Check(0x16, [1, 255], Decision.Ignore);
        Check(1, [0], Decision.Show);
        Check(0x34, [], Decision.Switch);
        Check(0x34, [], Decision.Ignore);
        Check(0x7777, [], Decision.Ignore);
        Console.WriteLine("PASS LAN control dispatch: PIN, ready, heartbeat, display restrictions and switch ACK");
    }

    private static async Task Expect<T>(Task operation)
        where T : Exception
    {
        try
        {
            await operation;
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }
}