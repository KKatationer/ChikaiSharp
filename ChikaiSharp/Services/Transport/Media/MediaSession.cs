using ChikaiSharp.Models;
using Google.Protobuf;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Tkproto;
using static System.Buffers.Binary.BinaryPrimitives;
using Kind = Tkproto.TakionMessage.Types.PayloadType;
using Step = ChikaiSharp.Services.TransportSession.Step;

namespace ChikaiSharp.Services;

internal sealed class MediaSession(
    ControlChannel control,
    ControlSession ctrl,
    bool ps5,
    int resolution,
    int fps,
    int bitrate,
    bool requestIdr,
    (VideoPacketReceiver Receiver, WindowsVideoSession.Sample Submit)? video,
    Action<int, ReadOnlySpan<byte>, int> device,
    Action<int, string?> status,
    PsnSession? remote = null) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly KeyframeRecovery recovery = new();
    private readonly DatagramTransport udp = control.Datagrams;
    private readonly ECDiffieHellman exchange = ECDiffieHellman.Create(ECCurve.CreateFromFriendlyName("secP256k1"));
    private readonly byte[] lastPad = new byte[17];

    private TakionChannel? media;
    private MediaCipher? outbound;
    private MediaCipher? inbound;
    private (int Down, int Up, int Rtt) network;
    private int phase;
    private string? failure;
    private int expected = 1;
    private ResolutionPayload[] profiles = [];
    private int profile = -1;
    private int last = -1;
    private long lastFrameTime;
    private int submitted = -1;
    private long lost;
    private long bytes;
    private long since = Stopwatch.GetTimestamp();
    private double bitrateMbps;
    private bool padReady;

    private int Codec => ctrl.ServerType is 0 or 1 ? 0 : ctrl.Codec;

    private void Advance(int expected)
    {
        Interlocked.CompareExchange(ref phase, expected + 1, expected);
        udp.Changed.Set();
    }

    private void Fail(string reason)
    {
        Interlocked.CompareExchange(ref failure, reason, null);
        Interlocked.Exchange(ref phase, -1);
        udp.Changed.Set();
    }

    private byte[] Big()
    {
        int preset = ctrl.ServerType == 0 && resolution == 4 ? 3 : resolution;
        var (width, height, rate) = preset switch
        {
            1 => (640, 360, 2000),
            2 => (960, 540, 6000),
            3 => (1280, 720, 10000),
            4 => (1920, 1080, 15000),
            _ => throw new ArgumentOutOfRangeException(nameof(resolution)),
        };
        var spec = new Dictionary<string, object>
        {
            ["sessionId"] = "sessionId4321",
            ["streamResolutions"] = new[]
            {
                new
                {
                    resolution = new { width, height },
                    maxFps = fps,
                    score = 10,
                },
            },
            ["network"] = new
            {
                bwKbpsSent = bitrate > 0 ? bitrate : rate,
                bwLoss = 0.001,
                mtu = network.Down,
                rtt = network.Rtt,
                ports = new[] { 53, 2053 },
            },
            ["slotId"] = 1,
            ["appSpecification"] = new
            {
                minFps = 30,
                minBandwidth = 0,
                extTitleId = "ps3",
                version = 1,
                timeLimit = 1,
                startTimeout = 100,
                afkTimeout = 100,
                afkTimeoutDisconnect = 100,
            },
            ["konan"] = new { ps3AccessToken = "accessToken", ps3RefreshToken = "refreshToken" },
            ["requestGameSpecification"] = new
            {
                model = "bravia_tv",
                platform = "android",
                audioChannels = "5.1",
                language = "sp",
                acceptButton = "X",
                connectedControllers = new[] { "xinput", "ds3", "ds4" },
                yuvCoefficient = "bt601",
                videoEncoderProfile = "hw4.1",
                audioEncoderProfile = "audio1",
                adaptiveStreamMode = ps5 ? "resize" : null,
            },
            ["userProfile"] = new
            {
                onlineId = "psnId",
                npId = "npId",
                region = "US",
                languagesUsed = new[] { "en", "jp" },
            },
        };
        if (ps5)
        {
            spec["videoCodec"] = Codec == 0 ? "avc" : "hevc";
            spec["dynamicRange"] = Codec == 2 ? "HDR" : "SDR";
        }
        spec["handshakeKey"] = Convert.ToBase64String(ctrl.HandshakeKey);
        var json = System.Text.Json.JsonSerializer.Serialize(spec, new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, });
        byte[] plain = Encoding.UTF8.GetBytes(json + "\0");
        byte[] bytes = ctrl.LaunchKey(plain);
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] ^= plain[i];
        var point = exchange.ExportParameters(false).Q;
        byte[] pub = [4, .. point.X!, .. point.Y!];
        return new TakionMessage
        {
            Type = Kind.Big,
            BigPayload = new()
            {
                ClientVersion = ps5 ? 12u : 9u,
                SessionKey = ctrl.SessionId,
                LaunchSpec = Convert.ToBase64String(bytes),
                EncryptedKey = ByteString.CopyFrom(new byte[4]),
                EcdhPubKey = ByteString.CopyFrom(pub),
                EcdhSig = ByteString.CopyFrom(HMACSHA256.HashData(ctrl.HandshakeKey, pub)),
            },
        }.ToByteArray();
    }

    private void Message(byte[] data, int type)
    {
        if (type != 0)
        {
            Pad(data, type);
            return;
        }
        var msg = TakionMessage.Parser.ParseFrom(data);
        if (msg.Type == Kind.Disconnect)
        {
            Fail("主机已结束串流。");
            return;
        }
        if (msg.Type == Kind.Bang && phase == 1)
        {
            if (msg.BangPayload is not { VersionAccepted: true, EncryptedKeyAccepted: true } bang)
                throw new InvalidDataException("主机拒绝媒体协商。");
            var pub = bang.EcdhPubKey.Span;
            if (
                pub.Length != 65
                || pub[0] != 4
                || !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(ctrl.HandshakeKey, pub), bang.EcdhSig.Span)
            )
                throw new CryptographicException("媒体公钥认证失败。");
            using var peer = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.CreateFromFriendlyName("secP256k1"), Q = new ECPoint { X = pub[1..33].ToArray(), Y = pub[33..].ToArray() }, });
            byte[] secret = exchange.DeriveRawSecretAgreement(peer.PublicKey);
            try
            {
                outbound = new MediaCipher(2, ctrl.HandshakeKey, secret);
                inbound = new MediaCipher(3, ctrl.HandshakeKey, secret);
                media!.SetCiphers(outbound, inbound);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
            Advance(1);
        }
        if (msg.Type != Kind.Streaminfo || phase != 2)
            return;
        var info = msg.StreamInfoPayload ?? throw new InvalidDataException("缺少媒体参数。");
        if (info.AudioHeader.Length != 14 || info.Resolution.Count is 0 or > 8)
            throw new InvalidDataException("媒体参数无效。");
        profiles = info.Resolution.ToArray();
        device(1, info.AudioHeader.Span, ReadInt32BigEndian(info.AudioHeader.Span[2..]));
        media!.SendMessage(new TakionMessage { Type = Kind.Streaminfoack }.ToByteArray(), 9);
        media.SendMessage(new TakionMessage { Type = Kind.Controllerconnection, ControllerConnectionPayload = new() { Connected = true, ControllerType = ControllerConnectionPayload.Types.ControllerType.Dualsense, }, }.ToByteArray(), 1);
        media.SendMessage(new TakionMessage { Type = Kind.Streaminfo, StreamInfoPayload = new() { AudioHeader = ByteString.CopyFrom(Convert.FromHexString("01100000BB80000001E000000001")), }, }.ToByteArray(), 1);
        status(7, null);
        Advance(2);
    }

    private void Pad(ReadOnlySpan<byte> data, int type)
    {
        switch (type)
        {
            case 7 when data.Length >= 3:
                device(4, data[1..3], 0);
                break;

            case 11 when data.Length >= 25:
                Span<byte> effects = stackalloc byte[22];
                data[1..3].CopyTo(effects);
                data[5..25].CopyTo(effects[2..]);
                device(5, effects, 0);
                break;

            case 9 when data.Length is 17 or 25:
                data = data[^17..];
                if (!padReady || lastPad[0] != data[0])
                    device(9, data[..1], 0);
                if (!padReady || !data[1..4].SequenceEqual(lastPad.AsSpan(1, 3)))
                    device(6, data[1..4], 0);
                if (data[4] != 0)
                    device(10, [], 0);
                if (!padReady || lastPad[12] != data[12])
                    device(8, data[12..13], 0);
                if (!padReady || lastPad[13] != data[13])
                    device(7, data[13..14], 0);
                data.CopyTo(lastPad);
                padReady = true;
                break;
        }
    }

    private void Av(MediaPacket packet)
    {
        if (!packet.Video)
        {
            int sources = packet.Fec & 15;
            if (packet.Codec != 5
                || sources + ((packet.Fec >> 4) & 15) != packet.Total
                || (packet.Fec >> 8) * packet.Total != packet.Data.Length)
                throw new InvalidDataException("音频布局无效。");

            if (!packet.Haptics && sources > 0)
                udp.Stats.Audio(packet.FrameIndex, sources);

            device(packet.Haptics ? 3 : 2, packet.Data, packet.FrameIndex << 16 | packet.Fec);
            return;
        }

        if (video is not { } output ||
            (uint)packet.Profile >= profiles.Length ||
            stop.IsCancellationRequested ||
            Volatile.Read(ref phase) < 0)
            return;

        if (VideoFilter != null && !VideoFilter(packet))
            return;

        void RequestKeyframe()
        {
            media!.SendMessage(MediaMessages.RequestIdr.ToArray(), 2);
            KeyframeRequested?.Invoke();
        }

        bool Submit(ReadOnlySpan<byte> sample, uint width = 0, uint height = 0)
        {
            var result = output.Submit(sample, width, height, Codec, packet.FrameIndex);
            if (result.Failure != null && !stop.IsCancellationRequested)
                Fail(result.Failure);
            if (result.RequestIdr && !stop.IsCancellationRequested)
            {
                // A local reset is not a missing range on the network.
                submitted = -1;
                if (recovery.Update(true, false, Environment.TickCount64) == KeyframeRecovery.Action.Request)
                    RequestKeyframe();
            }
            return result.Accepted;
        }

        var receiver = output.Receiver;
        var result = receiver.Push(
            packet.FrameIndex,
            packet.Profile,
            packet.UnitIndex,
            packet.Total,
            packet.Fec,
            packet.Data,
            out int received,
            out int missing);
        if (received + missing != 0)
            udp.Stats.Video(received, missing);

        if (result != VideoPacketReceiver.Result.Ready)
            return;

        if (profile != packet.Profile)
        {
            var header = profiles[packet.Profile];
            if (!Submit(header.VideoHeader.Span, header.Width, header.Height))
                return;
            profile = packet.Profile;
        }

        var data = receiver.Buffer.AsSpan(0, receiver.FrameLength);
        bytes += data.Length;

        var elapsed = Stopwatch.GetElapsedTime(since).TotalSeconds;
        if (elapsed >= 1)
        {
            Volatile.Write(ref bitrateMbps, bytes * 8e-6 / elapsed);
            bytes = 0;
            since = Stopwatch.GetTimestamp();
        }

        int gap = last < 0 ? 0 : unchecked((ushort)(packet.FrameIndex - last - 1));
        long now = Environment.TickCount64;
        if (lastFrameTime != 0 && now - lastFrameTime >= 100)
            Trace.WriteLine($"完整视频帧间隔 {now - lastFrameTime} ms，缺少 {gap} 帧。");
        lastFrameTime = now;
        bool intra = IsIntra(data, Codec);
        if (gap > 0)
            Interlocked.Add(ref lost, gap);

        // A correctly assembled dependent picture is still unusable until the decoder has a reference.
        // Advance the damage range from the last submitted picture, not the last received picture.
        if (submitted >= 0 && unchecked((ushort)(packet.FrameIndex - submitted)) > 1 && !intra)
        {
            Span<byte> corrupt = stackalloc byte[16];
            int length = MediaMessages.Corrupt(corrupt, (ushort)(submitted + 1), (ushort)(packet.FrameIndex - 1));
            media!.SendMessage(corrupt[..length].ToArray(), 2);
        }
        last = packet.FrameIndex;
        var action = recovery.Update(requestIdr && gap > 0 && !intra, intra, now);
        if (action == KeyframeRecovery.Action.Request)
            RequestKeyframe();

        if (action != KeyframeRecovery.Action.Pass)
            return;

        if (Submit(data))
            submitted = packet.FrameIndex;
    }

    internal ulong Lost => (ulong)Interlocked.Read(ref lost);

    internal double Bitrate => Volatile.Read(ref bitrateMbps);

    internal Func<MediaPacket, bool>? VideoFilter { get; init; }

    internal Action? KeyframeRequested { get; init; }

    internal int Microphone(byte[] packet, int length)
    {
        if (Volatile.Read(ref phase) != 4)
            return -1;
        try
        {
            media!.Microphone(packet.AsSpan(0, length));
            return 0;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            Trace.WriteLine($"Microphone: {ex.GetType().Name}");
            return -1;
        }
    }

    internal int Invoke(Step step, ReadOnlySpan<byte> data, int value)
    {
        try
        {
            switch (step)
            {
                case Step.Control or Step.ControlSend or Step.ControlReceive or Step.StopControl:
                    return ctrl.Step(step, data);

                case Step.Probe:
                    if (remote != null)
                    {
                        status(12, null);
                        remote.OpenData(udp, stop.Token);
                        status(13, null);
                    }
                    network = new NetworkProbe(udp, stop.Token).Run();
                    break;

                case Step.OpenMedia:
                    remote?.Switch(stop.Token);
                    if (ctrl.SessionId.Length == 0)
                        throw new InvalidDataException("主机未确认串流会话标识。");
                    media = new TakionChannel(udp, ps5 ? 12 : 9, 9296, () => Advance(0), () => Fail("媒体连接已断开。"), Message, Av, _ => { })
                    {
                        Mtu = Math.Min(network.Up, network.Down),
                    };
                    media.Start();
                    break;

                case Step.Status:
                    int current = Volatile.Read(ref phase);
                    return current < 0 ? -1
                        : current >= expected ? 1
                        : 0;

                case Step.Big:
                    expected = 2;
                    media!.SendMessage(Big(), 1);
                    break;

                case Step.StreamInfo:
                    expected = 3;
                    break;

                case Step.Connected:
                    if (Interlocked.CompareExchange(ref phase, 4, 3) != 3)
                        return -1;
                    status(1, null);
                    break;

                case Step.Message:
                    media!.SendMessage(data.ToArray(), 1);
                    break;

                case Step.Feedback:
                    Span<byte> feedback = stackalloc byte[64];
                    data.CopyTo(feedback);
                    media!.Feedback(feedback[..data.Length]);
                    break;

                case Step.Congestion:
                    if (Volatile.Read(ref phase) < 2)
                        return 0;
                    media!.Congestion(ReadUInt16LittleEndian(data), ReadUInt16LittleEndian(data[2..]));
                    break;

                case Step.CloseMedia:
                    media?.Dispose();
                    break;

                case Step.Cancel:
                    stop.Cancel();
                    control.StopWorker();
                    if (Volatile.Read(ref phase) < 1)
                        control.Cancel();
                    break;

                case Step.Finished:
                    status(stop.IsCancellationRequested ? 14 : value == 1 ? 5 : 3, failure ?? "串流连接结束。");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(step));
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or SocketException or ArgumentException or InvalidOperationException or CryptographicException or OperationCanceledException)
        {
            if (step == Step.Probe && !stop.IsCancellationRequested && (remote == null || remote.DataReady))
            {
                Trace.WriteLine($"LAN probe failed ({ex.GetType().Name}); using protocol defaults.");
                network = (1454, 1454, 1);
                return -1;
            }
            Fail($"{(remote == null ? "局域网" : "PSN")} {step}：{ex.GetType().Name}");
            return step == Step.Probe ? -2 : -1;
        }
    }

    internal static bool IsIntra(ReadOnlySpan<byte> data, int codec)
    {
        while (data.Length >= 4)
        {
            int start = data.IndexOf("\0\0\u0001"u8);
            if (start < 0 || start + 3 >= data.Length)
                break;
            data = data[(start + 3)..];
            if (codec == 0 ? (data[0] & 31) == 5 : ((data[0] >> 1) & 63) is >= 16 and <= 21)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        media?.Dispose();
        outbound?.Dispose();
        inbound?.Dispose();
        exchange.Dispose();
        stop.Dispose();
    }
}