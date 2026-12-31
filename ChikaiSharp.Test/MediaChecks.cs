using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using Step = ChikaiSharp.Services.TransportSession.Step;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class MediaChecks
{
    // Native feedback bodies indexed by the input step in CheckFeedback.
    private static readonly (string Ps4, string Ps5)[] StateVectors =
    [
        (
            "A0DD5DFF7FFF7FFF7F9999991956F2EF1FE2B4000000001D4C",
            "A0DD5DFF7FFF7FFF7F9999991956F2EF1FE2B4000000001D4C000001"
        ),
        (
            "A02162FF7FFF7FFF7F999966260EF3EF1FE69C000000001964",
            "A02162FF7FFF7FFF7F999966260EF3EF1FE69C000000001964000001"
        ),
        (
            "A06666FF7FFF7FFF7F99993333C6F3EF1FEA8400000000157C",
            "A06666FF7FFF7FFF7F99993333C6F3EF1FEA8400000000157C000001"
        ),
        (
            "A0AA6AFF7FFF7FFF7F9999FF3F76F4EF1FEE6C000000001194",
            "A0AA6AFF7FFF7FFF7F9999FF3F76F4EF1FEE6C000000001194000001"
        ),
        (
            "A0EE6EFF7FFF7FFF7F9999CC4C2EF5EF1FF254000000000DAC",
            "A0EE6EFF7FFF7FFF7F9999CC4C2EF5EF1FF254000000000DAC000001"
        ),
        (
            "A03273FF7FFF7FFF7F99999959DEF5EF1FF63C0000000009C4",
            "A03273FF7FFF7FFF7F99999959DEF5EF1FF63C0000000009C4000001"
        ),
        (
            "A07777FF7FFF7FFF7F9999666696F6EF1FFA240000000005DC",
            "A07777FF7FFF7FFF7F9999666696F6EF1FFA240000000005DC000001"
        ),
        (
            "A0BB7BFF7FFF7FFF7F9999327346F7EF1FFE0C0000000001F4",
            "A0BB7BFF7FFF7FFF7F9999327346F7EF1FFE0C0000000001F4000001"
        ),
        (
            "A0FF7FFF7FFF7FFF7F9999FF7FFEF7EF1F01F400000000FE0C",
            "A0FF7FFF7FFF7FFF7F9999FF7FFEF7EF1F01F400000000FE0C000001"
        ),
        (
            "A04384FF7FFF7FFF7F9999CC8CB6F8EF1F05DC00000000FA24",
            "A04384FF7FFF7FFF7F9999CC8CB6F8EF1F05DC00000000FA24000001"
        ),
        (
            "A08888FF7FFF7FFF7F9999999966F9EF1F09C400000000F63C",
            "A08888FF7FFF7FFF7F9999999966F9EF1F09C400000000F63C000001"
        ),
        (
            "A0CC8CFF7FFF7FFF7F999965A61EFAEF1F0DAC00000000F254",
            "A0CC8CFF7FFF7FFF7F999965A61EFAEF1F0DAC00000000F254000001"
        ),
        (
            "A01091FF7FFF7FFF7F999932B3CEFAEF1F119400000000EE6C",
            "A01091FF7FFF7FFF7F999932B3CEFAEF1F119400000000EE6C000001"
        ),
        (
            "A05495FF7FFF7FFF7F9999FFBF86FBEF1F157C00000000EA84",
            "A05495FF7FFF7FFF7F9999FFBF86FBEF1F157C00000000EA84000001"
        ),
        (
            "A09999FF7FFF7FFF7F9999CCCC36FCEF1F196400000000E69C",
            "A09999FF7FFF7FFF7F9999CCCC36FCEF1F196400000000E69C000001"
        ),
        (
            "A0DD9DFF7FFF7FFF7F999998D9EEFCEF1F1D4C00000000E2B4",
            "A0DD9DFF7FFF7FFF7F999998D9EEFCEF1F1D4C00000000E2B4000001"
        ),
    ];

    [TestMethod]
    public async Task SessionReleasesResourcesOnFailure()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        foreach (
            var failure in new Step?[]
            {
                null,
                Step.Control,
                Step.Probe,
                Step.OpenMedia,
                Step.Big,
                Step.StreamInfo,
                Step.Connected,
                Step.Status,
            }
        )
            await CheckLifecycle(failure, token);
        Console.WriteLine("PASS managed lifecycle: control cancellation, probe failure, media startup, disconnect and release order");
    }

    [TestMethod]
    public void AudioUnitsReorderAndRecover()
    {
        var samples = new List<int>();
        void Emit(ReadOnlySpan<byte> bytes) => samples.Add(bytes.IsEmpty ? -1 : bytes[0]);
        var audio = new AudioUnits(false, Emit);
        audio.Receive([1], (65534 << 16) | 0x101);
        audio.Receive([3, 2], 0x111);
        audio.Receive([3], 0x101);
        audio.Receive([5], 2 << 16 | 0x101);
        audio.Receive([4], 1 << 16 | 0x101);
        audio.Receive([6], 3 << 16 | 0x101);
        audio.Receive([10], 7 << 16 | 0x101);
        audio.Receive([11], 8 << 16 | 0x101);
        if (!samples.SequenceEqual([1, 2, 3, 4, 5, 6, -1, -1]))
            throw new InvalidDataException("Audio reorder failed");
        audio.Receive([8], 1000 << 16 | 0x101);
        if (samples.Count != 8)
            throw new InvalidDataException("Unbounded loss concealment");
        var haptic = new AudioUnits(true, Emit);
        samples.Clear();
        haptic.Receive([1, 2], 0x102);
        haptic.Receive([2], 1 << 16 | 0x101);
        haptic.Receive([3], 2 << 16 | 0x101);
        if (!samples.SequenceEqual([1, 2, 3]))
            throw new InvalidDataException("Haptic sequence mismatch");
        Console.WriteLine("PASS audio redundancy, reorder, wrap, concealment, jump and haptic deduplication");
    }

    [TestMethod]
    public void MicrophonePacketsRetainHistoryAcrossWrap()
    {
        foreach (bool ps5 in new[] { false, true })
        {
            int count = 0;
            int Send(byte[] packet, int length)
            {
                var header = packet.AsSpan(0, ps5 ? 20 : 19);
                var body = packet.AsSpan(header.Length);
                int current = count % 251 + 1;
                if (
                    length != header.Length + 120
                    || packet[0] != 3
                    || packet[9] != 5
                    || BinaryPrimitives.ReadUInt16BigEndian(header[1..]) != (ushort)count
                    || BinaryPrimitives.ReadUInt16BigEndian(header[3..]) != (ushort)(count + 1)
                    || BinaryPrimitives.ReadUInt32BigEndian(header[5..]) != 141345
                    || header[10..].ContainsAnyExcept((byte)0)
                    || body[..40].ContainsAnyExcept((byte)current)
                    || body[40..80]
                        .ContainsAnyExcept((byte)(count == 65536 ? current : Math.Max(0, count - 2) % 251 + 1))
                    || body[80..]
                        .ContainsAnyExcept((byte)(count == 65536 ? current : Math.Max(0, count - 1) % 251 + 1))
                )
                    throw new InvalidDataException($"Invalid microphone history at {count}");
                Array.Fill(packet, (byte)0xff);
                count++;
                return 0;
            }
            var sender = new MicrophonePackets(ps5, Send);
            var opus = new byte[40];
            for (int i = 0; i <= 65536; i++)
            {
                if (i == 65536)
                    sender.ClearHistory();
                Array.Fill(opus, (byte)(i % 251 + 1));
                sender.Push(opus, opus.Length);
            }
            if (count != 65537)
                throw new InvalidDataException("Missing microphone packets");
        }
        Console.WriteLine("PASS microphone PS4/PS5 headers, history, in-place transport, mute reset, wrap");
    }

    [TestMethod]
    public void ReliableDatagramsRespectAckAndRetryLimits()
    {
        var sender = new ReliableDatagrams();
        Span<uint> removed = stackalloc uint[4];
        sender.Track(uint.MaxValue - 1, [1], 0);
        sender.Track(uint.MaxValue, [2], 0);
        sender.Track(0, [3], 0);
        sender.Track(1, [4], 0);
        if (
            sender.Ack(0, removed) != 3
            || removed[0] != uint.MaxValue - 1
            || removed[1] != uint.MaxValue
            || removed[2] != 0
            || sender.Ack(0, removed) != 0
            || sender.Ack(uint.MaxValue, removed) != 0
        )
            throw new InvalidDataException("Incorrect cumulative or wrapped ACK");
        int retries = 0;
        void Send(byte[] data)
        {
            if (data.Length != 1 || data[0] != 4)
                throw new InvalidDataException("Acknowledged packet resent");
            retries++;
        }
        if (sender.Resend(199, Send) != 1 || retries != 0)
            throw new InvalidDataException("Early retry");
        for (int i = 1; i <= 26; i++)
            sender.Resend(200 * i, Send);
        if (retries != 25 || sender.Ack(1, removed) != 0)
            throw new InvalidDataException("Retry bound failed");
        sender.Ack(2, removed);
        sender.Track(2, [99], 6000);
        sender.Resend(6500, Send);
        Console.WriteLine("PASS reliable UDP cumulative ACK, wrap, duplicate, early ACK and retry limit");
    }

    [TestMethod]
    public void FeedbackMatchesControllerVectors()
    {
        var state = ControllerState.Idle;
        byte[] packet = new byte[64];
        foreach (bool ps5 in new[] { false, true })
        {
            for (int i = 0; i < 16; i++)
            {
                state.LeftX = (short)(i * 1000 - 7500);
                state.RightY = (short)(-state.LeftX);
                state.Gx = i - 8;
                state.Az = (i - 8) / 2f;
                state.X = (i - 8) / 16f;
                state.W = MathF.Sqrt(1 - state.X * state.X);
                string reference = ps5 ? StateVectors[i].Ps5 : StateVectors[i].Ps4;
                int count = ps5 ? 28 : 25;
                int n = ControllerFeedback.FormatState(packet, state, ps5, 0x1234);
                if (
                    count != n - 12
                    || Convert.ToHexString(packet.AsSpan(12, count)) != reference
                    || packet[0] != 6
                    || BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(1)) != 0x1234
                )
                    throw new InvalidDataException($"Controller state encoding mismatch: ps5={ps5}, step={i}");
            }
        }
        var feedback = new ControllerFeedback(true);
        if (feedback.Next(packet, 0, out _) != 40)
            throw new InvalidDataException("Missing idle feedback");
        state = ControllerState.Idle;
        state.Buttons = 1;
        state.First = new ControllerTouch
        {
            Id = 3,
            X = 0x123,
            Y = 0x234,
        };
        state.R2 = 94;
        if (!feedback.Update(state) || feedback.Update(state))
            throw new InvalidDataException("Duplicate feedback");
        void History(int time, int sequence, string hex)
        {
            int length = feedback.Next(packet, time, out _);
            if (
                length < 14
                || packet[0] != 1
                || packet[2] != sequence
                || packet[3] != sequence
                || Convert.ToHexString(packet.AsSpan(12, length - 12)) != hex
            )
                throw new InvalidDataException($"History event mismatch: {sequence}");
            Array.Fill(packet, (byte)0xee);
        }
        History(1, 0, "D003123234");
        History(1, 1, "8088FFD003123234");
        History(1, 2, "80875E8088FFD003123234");
        feedback.Update(ControllerState.Idle);
        History(2, 3, "80880080875E8088FFD003123234");
        History(2, 4, "C00312323480880080875E8088FFD003123234");
        const string released = "808700C00312323480880080875E8088FFD003123234";
        History(2, 5, released);
        if (feedback.Next(packet, 21, out long next) != 0 || next != 22)
            throw new InvalidDataException("Early resend");
        foreach (int due in new[] { 22, 52, 102 })
            History(due, 5, released);
        if (feedback.Next(packet, 200, out _) != 40)
            throw new InvalidDataException("Missing periodic feedback");
        History(202, 5, released);
        if (feedback.Next(packet, 203, out _) != 0)
            throw new InvalidDataException("Excess history resend");
        Console.WriteLine("PASS 32 native PS4/PS5 state vectors, touch/button order, triggers and tail resend timing");
    }

    [TestMethod]
    public void RecoveryThrottlesRepeatedRequests()
    {
        Span<byte> wire = stackalloc byte[16];
        int size = MediaMessages.Corrupt(wire, 65535, 0);
        if (
            Convert.ToHexString(wire[..size]) != "0805320608FFFF031000"
            || Convert.ToHexString(MediaMessages.RequestIdr) != "0819"
            || Convert.ToHexString(MediaMessages.Heartbeat) != "0803"
            || Convert.ToHexString(MediaMessages.Disconnect)
                != "080852160A14436C69656E7420446973636F6E6E656374696E67"
        )
            throw new InvalidDataException("Media control wire mismatch");
        var recovery = new KeyframeRecovery();
        if (
            recovery.Update(true, false, 0) != KeyframeRecovery.Action.Request
            || recovery.Update(true, false, 999) != KeyframeRecovery.Action.Skip
            || recovery.Update(false, false, 1000) != KeyframeRecovery.Action.Request
            || recovery.Update(false, true, 1001) != KeyframeRecovery.Action.Pass
            || recovery.Update(false, false, 2100) != KeyframeRecovery.Action.Pass
        )
            throw new InvalidDataException("IDR recovery state mismatch");
        Console.WriteLine("PASS corrupt range wrap, IDR request suppression, retry, resume and media messages");
    }

    private static async Task CheckLifecycle(Step? failure, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var control = new ControlChannel("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        var opening = control.OpenAsync([1], new byte[512]);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        await stream.ReadExactlyAsync(new byte[1], token);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), token);
        await opening;
        var trace = new ConcurrentQueue<Step>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool active = false;
        int Invoke(Step step, ReadOnlySpan<byte> data, int value)
        {
            trace.Enqueue(step);
            if (step == Step.Control)
            {
                if (failure == Step.Control)
                    reached.TrySetResult();
                else
                    control.MarkReady();
            }
            if (step == Step.Cancel)
            {
                control.StopWorker();
                if (failure == Step.Control)
                    control.Cancel();
            }
            if (step == Step.Finished || (step == Step.Feedback && failure is null or Step.Probe))
                reached.TrySetResult();
            if (step == Step.Connected)
                active = true;
            if (step == Step.Status)
                return !active ? 1
                    : failure == Step.Status ? -1
                    : 0;
            if (step == Step.ControlSend && !data.SequenceEqual("\0P"u8))
                return -1;
            return step == failure && step != Step.Control ? -1 : 0;
        }
        using var lan = new TransportSession(Invoke, control, true, 0.05);
        await reached.Task.WaitAsync(token);
        if (failure == null)
            control.Queue(0x50, []);
        lan.Dispose();
        var calls = trace.ToArray();
        int Count(Step step) => calls.Count(x => x == step);
        bool opened = failure is not (Step.Control or Step.OpenMedia);
        if (
            Count(Step.StopControl) != 1
            || Count(Step.Finished) != 1
            || calls[^1] != Step.Finished
            || Count(Step.CloseMedia) != (opened ? 1 : 0)
            || Count(Step.ControlSend) != (failure == null ? 1 : 0)
            || (lan.Failure == null) != (failure is null or Step.Control or Step.Probe)
            || (
                opened
                && Array.IndexOf(calls, Step.CloseMedia) > Array.IndexOf(calls, Step.StopControl)
            )
        )
            throw new InvalidDataException($"Bad lifecycle at {failure}: {string.Join(',', calls)}");
    }
}
