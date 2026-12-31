using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ChikaiSharp.Services;
using static ChikaiSharp.Services.WindowsAudio;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class DeviceTests
{
    [TestMethod]
    public void OpusRoundTripPreservesWireFormatWithoutPerPacketAllocations()
    {
        var encoder = new MicrophoneEncoder();
        var decoder = new PlaybackDecoder(Rate, 2);
        var pcm = new short[2 * Frame];
        var decoded = new short[pcm.Length];
        var packet = new byte[PacketSize];
        long allocated = 0;
        for (int i = 0; i < 600; i++)
        {
            if (i == 100)
                for (int j = 0; j < Frame; j++)
                    pcm[2 * j] = pcm[2 * j + 1] = (short)(12000 * Math.Sin(j * Math.PI / 24));
            long start = GC.GetAllocatedBytesForCurrentThread();
            int length = encoder.Encode(pcm, packet);
            int frames = decoder.Decode(packet, decoded, Frame);
            long end = GC.GetAllocatedBytesForCurrentThread();
            if (i >= 100)
                allocated += end - start;
            Assert.AreEqual(PacketSize, length);
            Assert.AreEqual(Frame, frames);
            if (i > 110)
                Assert.IsTrue(decoded.AsSpan().ContainsAnyExcept((short)0));
        }
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(Frame, decoder.Decode([], decoded, Frame));
    }

    [TestMethod]
    public void OpusRejectsInvalidBufferSizes()
    {
        var encoder = new MicrophoneEncoder();
        var decoder = new PlaybackDecoder(Rate, 2);
        var packet = new byte[PacketSize];
        var pcm = new short[2 * Frame];
        Assert.ThrowsExactly<ArgumentException>(() => encoder.Encode([], packet));
        Assert.ThrowsExactly<ArgumentException>(() => encoder.Encode(pcm, new byte[PacketSize - 1]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => decoder.Decode(packet, new short[1], Frame));
    }

    [TestMethod]
    public void OpusPlaybackConcealsLossAndBoundsLatency()
    {
        using var audio = new WindowsAudio("", 9600, false, 6, 30, (_, _) => 0, message => Assert.Fail(message));
        var sink = new AudioPlayback(audio, 2, Rate);
        var encoder = new MicrophoneEncoder();
        var packet = new byte[PacketSize];
        var pcm = new short[2 * Frame];
        var output = new byte[4 * Frame];
        for (int i = 0; i < Frame; i++)
            pcm[i * 2] = pcm[i * 2 + 1] = (short)(12000 * Math.Sin(i * Math.PI / 24));
        for (int i = 0; i < 8; i++)
        {
            Assert.AreEqual(PacketSize, encoder.Encode(pcm, packet));
            sink.Push(packet);
        }
        Assert.AreEqual(sink.CapacityBytes, sink.BufferedBytes);
        Assert.AreEqual(8L * Frame, audio.DecodedFrames);
        Assert.AreEqual(output.Length, sink.Read(output));
        Assert.IsTrue(audio.NonSilentFrames > 0);
        audio.Volume(0);
        for (int i = 0; i < 5; i++)
        {
            sink.Read(output);
            Assert.IsFalse(output.AsSpan().ContainsAnyExcept((byte)0));
        }
        Assert.AreEqual(6L * Frame, audio.SubmittedFrames);
        Assert.AreEqual((long)Frame, audio.ConcealedFrames);
        Assert.AreEqual(0L, audio.NetworkLost);
        Assert.AreEqual(3L * Frame, audio.Discarded);
        Assert.AreEqual(6 * Frame * 4, sink.CapacityBytes);
        sink.Push([]);
        Assert.AreEqual(4 * Frame, sink.BufferedBytes);
        Assert.AreEqual(2L * Frame, audio.ConcealedFrames);
        Assert.AreEqual((long)Frame, audio.NetworkLost);
        for (int i = 0; i < 15; i++)
            sink.Read(output);
        Assert.AreEqual(10 * Frame * 4, sink.CapacityBytes);
        for (int i = 0; i < 500; i++)
        {
            sink.Push(packet);
            sink.Read(output);
        }
        Assert.AreEqual(9 * Frame * 4, sink.CapacityBytes);
    }

    [TestMethod]
    public void SpeechSuppressesEchoAndNoise()
    {
        static double Power(short[] samples) => samples.Sum(x => (double)x * x);
        var random = new Random(42);
        var pcm = new short[2 * Frame];
        var filter = new SpeechProcessor(0, 30);
        for (int i = 0; i < Frame; i++)
            pcm[2 * i] = pcm[2 * i + 1] = (short)random.Next(-12000, 12001);
        filter.Reference(pcm, 2, Rate);
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] /= 2;
        double before = Power(pcm);
        filter.Process(pcm, Rate + 1234);
        Assert.IsTrue(Power(pcm) < before * .01);
        filter = new SpeechProcessor(12, 0);
        for (int i = 0; i < 10; i++)
        {
            for (int j = 0; j < Frame; j++)
                pcm[2 * j] = pcm[2 * j + 1] = (short)random.Next(-160, 161);
            before = Power(pcm);
            filter.Process(pcm, i * Frame);
        }
        Assert.IsTrue(Power(pcm) < before * .1);
    }

    [TestMethod]
    [DataRow(true, 20)]
    [DataRow(false, 19)]
    public void MutingClearsMicrophoneHistoryWithoutResettingSequence(bool ps5, int headerSize)
    {
        var packets = new List<byte[]>();
        int Send(byte[] packet, int length)
        {
            packets.Add(packet[..length]);
            return 0;
        }

        using var audio = new WindowsAudio(
            "",
            9600,
            false,
            6,
            30,
            ps5,
            Send,
            message => Assert.Fail(message));
        var frame = new byte[PacketSize];
        Array.Fill(frame, (byte)1);
        Assert.AreEqual(0, audio.send(frame, frame.Length));
        Array.Fill(frame, (byte)2);
        Assert.AreEqual(0, audio.send(frame, frame.Length));
        Assert.IsTrue(audio.Microphone(false, null));
        Array.Fill(frame, (byte)3);
        Assert.AreEqual(0, audio.send(frame, frame.Length));

        Assert.AreEqual(3, packets.Count);
        Assert.AreEqual(headerSize + 3 * PacketSize, packets[2].Length);
        Assert.AreEqual((ushort)2, BinaryPrimitives.ReadUInt16BigEndian(packets[2].AsSpan(1)));
        Assert.IsFalse(packets[1].AsSpan(headerSize + PacketSize).ContainsAnyExcept((byte)1));
        Assert.IsFalse(packets[2].AsSpan(headerSize).ContainsAnyExcept((byte)3));
    }

    [TestMethod]
    public void CaptureJoinsPartialFramesWithoutOpeningMicrophone()
    {
        using var sent = new ManualResetEventSlim();
        int encoded = 0;
        string? failure = null;
        using var audio = new WindowsAudio("", 9600, true, 6, 30, (data, length) =>
        {
            if (length != PacketSize || data.Length != PacketSize)
                failure = "Capture CBR";
            if (Interlocked.Increment(ref encoded) == 2)
                sent.Set();
            return 0;
        }, reason =>
        {
            failure = reason;
            sent.Set();
        });
        using (var worker = new MicrophoneCapture(audio, new SpeechProcessor(6, 30)))
        {
            var samples = new byte[Frame * 4];
            worker.Receive(samples.AsSpan(0, samples.Length / 2), default, 0, 0);
            worker.Receive(samples, default, 0, 0);
            worker.Receive(samples.AsSpan(samples.Length / 2), default, 0, 0);
            Assert.IsTrue(sent.Wait(TimeSpan.FromSeconds(3)));
        }
        Assert.IsNull(failure);
        Assert.AreEqual(2, encoded);
    }

    [TestMethod]
    public void DualSenseHapticsRouteLeftAndRightToRearChannels()
    {
        var format = DualSenseDevice.HapticFormat;
        Assert.AreEqual(0x33, format.ChannelMask);
        Assert.AreEqual(48000, format.SampleRate);
        Assert.AreEqual(16, format.BitsPerSample);
        Assert.AreEqual(4, format.Channels);

        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var pad = controller.DualSense;
        var samples = new short[60];
        for (int i = 0; i < samples.Length; i += 2)
        {
            samples[i] = 1600;
            samples[i + 1] = -3200;
        }
        pad.Expand(samples);
        var output = MemoryMarshal.Cast<byte, short>(pad.HapticBuffer);
        Assert.AreEqual(480 * 4, output.Length);
        for (int frame = 0; frame < 480; frame++)
        {
            int offset = frame * 4;
            int ramp = Math.Min(frame + 1, 16);
            Assert.AreEqual((short)0, output[offset]);
            Assert.AreEqual((short)0, output[offset + 1]);
            Assert.AreEqual((short)(100 * ramp), output[offset + 2]);
            Assert.AreEqual((short)(-200 * ramp), output[offset + 3]);
        }
    }

    [TestMethod]
    public void XInputTraditionalRumbleStopsOnTimeout()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();

        controller.Event(4, [7, 9]);
        Assert.AreEqual(0x09000700u, device.TakeMotors(0));
        controller.Event(8, [2]);
        Assert.AreEqual(0x04800380u, device.TakeMotors(0));
        Assert.IsNull(device.TakeMotors(controller.MotorEnd - 1));
        Assert.AreEqual(0u, device.TakeMotors(controller.MotorEnd));
    }

    [TestMethod]
    public void XInputConvertsHapticPacketsAndStopsAfterOneEmptyWindow()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();
        var pcm = new byte[120];
        MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Fill(short.MinValue);
        controller.ReceiveHaptics(pcm, (1 << 16) | (120 << 8) | 1);
        controller.ReceiveHaptics(pcm, (2 << 16) | (120 << 8) | 1);

        long tick = device.NextHapticTick;
        Assert.IsTrue(tick > 0);
        Assert.IsNull(device.TakeMotors(tick - 1));
        // Layout decoding starts with 16 silent stereo samples: (30583 + 65535 + 0) / 3.
        Assert.AreEqual(0x7d277d27u, device.TakeMotors(tick));
        Assert.IsNull(device.TakeMotors(tick + 29));
        Assert.AreEqual(0u, device.TakeMotors(tick + 30));
        Assert.IsNull(device.TakeMotors(tick + 60));
    }

    [TestMethod]
    public void XInputAveragesThreeHapticPacketsAndQueuesTheFourth()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();
        var pcm = new byte[120];
        foreach (short sample in new short[] { 1024, 2048, 3072, 12288 })
        {
            MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Fill(sample);
            device.Haptics(pcm, 100);
        }

        Assert.IsNull(device.TakeMotors(129));
        Assert.AreEqual(0x10001000u, device.TakeMotors(130));
        Assert.AreEqual(0x20002000u, device.TakeMotors(160));
        Assert.AreEqual(0u, device.TakeMotors(190));
    }

    [TestMethod]
    public void XInputDistinguishesFullStrengthFromNoMotorUpdate()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();
        var pcm = new byte[120];
        MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Fill(short.MinValue);
        for (int i = 0; i < 3; i++)
            device.Haptics(pcm, 100 + i * 10);

        Assert.AreEqual(uint.MaxValue, device.TakeMotors(130));
        Assert.IsNull(device.TakeMotors(131));
        Assert.AreEqual(0u, device.TakeMotors(160));
    }

    [TestMethod]
    public void XInputLatestMotorWriteWinsAcrossRumbleAndHaptics()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();
        var pcm = new byte[120];
        MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Fill(8192);
        device.Haptics(pcm, 100);
        controller.Event(4, [7, 9]);
        Assert.AreEqual(0x09000700u, device.TakeMotors(110));
        Assert.AreEqual(0x15551555u, device.TakeMotors(130));
        Assert.AreEqual(0L, controller.MotorEnd);
        controller.Event(4, [0, 0]);
        Assert.AreEqual(0u, device.TakeMotors(140));
        controller.Event(4, [1, 2]);
        Assert.AreEqual(0x02000100u, device.TakeMotors(150));
        Assert.AreEqual(0u, device.TakeMotors(160));
        Assert.IsNull(device.TakeMotors(170));
    }

    [TestMethod]
    public void XInputHapticsRespectGainDisableAndDisconnect()
    {
        using var controller = new ControllerService(true, message => Assert.Fail(message));
        var device = controller.ActivateXInput();
        var pcm = new byte[120];
        MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Fill(8192);
        controller.Gains(0, 0.5f);
        controller.Event(3, pcm);
        Assert.AreEqual(0x0aaa0aaau, device.TakeMotors(device.NextHapticTick));
        controller.Event(8, [0]);
        controller.Event(3, pcm);
        Assert.AreEqual(0u, device.TakeMotors(0));
        Assert.AreEqual(0L, device.NextHapticTick);

        controller.Event(8, [1]);
        controller.Event(3, pcm);
        Assert.IsTrue(device.NextHapticTick > 0);
        controller.Disconnect();
        controller.Event(3, pcm);
        Assert.AreEqual(0L, controller.ActivateXInput().NextHapticTick);
        Assert.IsNull(device.TakeMotors(long.MaxValue));
    }

    [TestMethod]
    public void ControllerReportsMapMotionTouchAndEffects()
    {
        using var pad = new ControllerService(true, message => Assert.Fail(message));
        var device = pad.DualSense;
        var xbox = XInputDevice.MapXbox(new XInputDevice.Xbox
        {
            Buttons = 0xf7ff,
            LY = short.MinValue,
            Left = 219,
        });
        Assert.IsTrue(xbox.Buttons == 0xbfff && xbox.LeftY == short.MaxValue && xbox.L2 == 219);
        var usb = new byte[64];
        usb[0] = 1;
        usb[2] = 255;
        usb[5] = 210;
        usb[8] = 0xf1;
        usb[9] = 0xff;
        usb[10] = 7;
        usb[25] = 32;
        usb[34] = 0x7f;
        usb[35] = 0x77;
        usb[36] = 0x43;
        usb[37] = 128;
        device.Decode(usb);
        var state = pad.Merge(false, 1, out bool toggle);
        Assert.IsTrue(toggle && state.Buttons == 0xff6f && state.L2 == 210);
        Assert.IsTrue(state.LeftX == short.MinValue && state.LeftY == short.MaxValue);
        Assert.IsTrue(state.First is { X: 1919, Y: 1079, Id: 0 } && state.Second.Id == -1);
        Assert.IsTrue(state.Ay == 1 && state.W > 0.999f);
        pad.Pointer(0, true, -1, 2);
        Assert.IsTrue(pad.Merge(false, 1, out toggle).First is { X: 0, Y: 1079, Id: 1 } && !toggle);
        Assert.AreEqual(0u, pad.Merge(true, 0, out _).Buttons);
        Assert.AreEqual((sbyte)-1, pad.Merge(false, 3, out _).First.Id);
        var bt = new byte[78];
        bt[0] = 0x31;
        usb.AsSpan(1).CopyTo(bt.AsSpan(2));
        bt[9] = 0x28;
        bt[10] = bt[11] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(bt.AsSpan(74), DualSenseDevice.Crc(0xa1, bt.AsSpan(0, 74)));
        device.Decode(bt);
        bt[9] = 0;
        device.Decode(bt);
        Assert.AreEqual(1u, pad.Merge(false, 1, out _).Buttons);
        Assert.AreEqual(0xcbf43926u, DualSenseDevice.Crc(49, "23456789"u8));
        pad.Event(4, [7, 9]);
        pad.Event(5, Enumerable.Range(1, 22).Select(i => (byte)i).ToArray());
        pad.Event(6, [5, 6, 7]);
        pad.Event(7, [3]);
        pad.Event(8, [2]);
        pad.Event(9, [1]);
        device.Output(bt, true, 17, false, false);
        Assert.IsTrue(bt[1] == 16 && bt[2] == 16 && bt[5] == 9 && bt[6] == 7 && bt[39] == 0x92);
        Assert.IsTrue(bt[13] == 2 && bt[23] == 22 && bt[24] == 1 && bt[34] == 12 && bt[46] == 10 && bt[49] == 7);
        pad.Event(7, [0]);
        pad.Muted(false);
        device.Output(usb, false, 0, false, true);
        Assert.IsTrue(usb[0] == 2 && usb[9] == 0 && usb[11] == 5 && usb[22] == 5);
        var pcm = new byte[120];
        var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        samples.Fill(short.MinValue);
        device.Expand(samples);
        var frames = MemoryMarshal.Cast<byte, short>(device.HapticBuffer);
        Assert.IsTrue(frames[^4] == 0 && frames[^3] == 0 && frames[^2] == short.MinValue && frames[^1] == short.MinValue);
        for (int i = 0; i < 3; i++)
            device.Haptics(pcm);
        device.FlushFallback(Environment.TickCount64 + 100);
        device.Output(bt, true, 18, false, false);
        Assert.IsTrue(bt[5] == 255 && bt[6] == 255);
        device.FlushFallback(Environment.TickCount64 + 200);
        device.Output(bt, true, 19, false, false);
        Assert.IsTrue(bt[5] == 0 && bt[6] == 0);
        pad.Disconnect();
        var released = pad.Merge(false, 1, out toggle);
        Assert.IsTrue(!toggle && released.Buttons == 0 && released.First.Id == -1 && released.Second.Id == -1);
        Array.Clear(usb);
        usb[0] = 1;
        device.Decode(usb);
        usb[8] = 0x28;
        usb[33] = usb[37] = 128;
        BinaryPrimitives.WriteInt16LittleEndian(usb.AsSpan(16), 1440);
        BinaryPrimitives.WriteUInt32LittleEndian(usb.AsSpan(28), 30000);
        device.Decode(usb);
        var resumed = pad.Merge(false, 1, out _);
        Assert.IsTrue(resumed.Buttons == 1 && resumed.Gx > 1.5f && MathF.Abs(resumed.X) > 0.001f);
    }
}
