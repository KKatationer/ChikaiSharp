using HidSharp;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using State = ChikaiSharp.Services.ControllerFeedback.State;
using Touch = ChikaiSharp.Services.ControllerFeedback.Touch;

namespace ChikaiSharp.Services;

internal sealed class DualSenseDevice(ControllerService controller) : IControllerDevice
{
    private const Speakers HapticSpeakers =
        Speakers.FrontLeft | Speakers.FrontRight | Speakers.BackLeft | Speakers.BackRight;

    internal static readonly WaveFormatExtensible HapticFormat = new(48000, 16, 4, (int)HapticSpeakers);

    private readonly Queue<int> packets = new(6);
    private readonly int[] contacts = [-1, -1];
    private readonly byte[] quad = new byte[HapticFormat.AverageBytesPerSecond / 100];
    private HidStream? stream;
    private byte[] read = [];
    private byte[] write = [];
    private bool initialized;
    private bool bt;
    private bool released;
    private int sequence;
    private long start;
    private long last;
    private long nextAudio;
    private float hapticGain = 1;
    private long tick;
    private bool fallback;
    private WasapiPlayer? audio;
    private MMDevice? endpoint;
    private BufferedWaveProvider? buffer;
    private int previousLeft;
    private int previousRight;
    private byte triggerLevel = 1;
    private bool muted = true;
    private bool dirty;
    private bool legacy;
    private byte[]? triggers;
    private byte[]? color;
    private int player = -1;
    private PadMotion motion = new(null);

    internal ReadOnlySpan<byte> HapticBuffer => quad;

    private static IEnumerable<HidDevice> SonyPads()
    {
        return DeviceList.Local.GetHidDevices(0x054c)
            .Where(device => device.ProductID is 0x0ce6 or 0x0df2);
    }

    internal static bool DeviceError(Exception ex) => ex is IOException
        or UnauthorizedAccessException
        or COMException
        or InvalidOperationException
        or NotSupportedException
        or TimeoutException
        or ArgumentException
        or Win32Exception
        or CoreAudioException;

    private static HidStream? OpenPad()
    {
        try
        {
            foreach (var device in SonyPads())
            {
                try
                {
                    if (
                        device.GetMaxInputReportLength() >= 64
                        && device.GetMaxOutputReportLength() >= 48
                        && device.TryOpen(out HidStream stream)
                    )
                        return stream;
                }
                catch (Exception e) when (DeviceError(e))
                {
                    Trace.WriteLine(e.Message);
                }
            }
        }
        catch (Exception e) when (DeviceError(e))
        {
            Trace.WriteLine(e.Message);
        }
        return null;
    }

    private static byte[]? Feature(HidStream stream, byte id, int length)
    {
        try
        {
            byte[] buffer = new byte[Math.Max(length, stream.Device.GetMaxFeatureReportLength())];
            buffer[0] = id;
            stream.GetFeature(buffer);
            return buffer;
        }
        catch (Exception e) when (DeviceError(e))
        {
            Trace.WriteLine(e.Message);
            return null;
        }
    }

    private void ClearFallback()
    {
        if (fallback)
            controller.Rumble(0, 0);
        fallback = false;
        packets.Clear();
        tick = 0;
    }

    private void ClearAudio()
    {
        buffer?.ClearBuffer();
        previousLeft = previousRight = 0;
    }

    private void CloseAudio()
    {
        lock (controller.Gate)
        {
            ClearAudio();
            buffer = null;
        }
        try
        {
            audio?.Dispose();
        }
        catch (Exception e) when (DeviceError(e))
        {
            Trace.WriteLine(e.Message);
        }
        audio = null;
        endpoint?.Dispose();
        endpoint = null;
    }

    private bool TryOpenHaptics(MMDevice device)
    {
        WasapiPlayer? player = null;
        try
        {
            string name = device.FriendlyName;
            if (!name.Contains("DualSense", StringComparison.OrdinalIgnoreCase) && !name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase))
                return false;

            player = WindowsAudio.CreatePlayer(device);
            var mix = player.DeviceMixFormat;
            if (mix.Channels != HapticFormat.Channels || mix.SampleRate != HapticFormat.SampleRate)
            {
                Trace.WriteLine($"DualSense haptics: unsupported mix format {mix}");
                return false;
            }

            var queue = new BufferedWaveProvider(HapticFormat, TimeSpan.FromMilliseconds(80))
            {
                ReadFully = true,
                DiscardOnBufferOverflow = true,
            };
            player.Init(queue);
            player.Play();
            lock (controller.Gate)
            {
                ClearFallback();
                buffer = queue;
                audio = player;
                endpoint = device;
            }
            return true;
        }
        catch (Exception e) when (DeviceError(e))
        {
            Trace.WriteLine($"DualSense haptics initialization: {e}");
            return false;
        }
        finally
        {
            if (!ReferenceEquals(endpoint, device))
            {
                using (device)
                {
                    player?.Dispose();
                }
            }
        }
    }

    private long RetryAudio(long now)
    {
        const int healthCheckMs = 500;
        const int retryMs = 3000;
        try
        {
            if (audio?.PlaybackState == PlaybackState.Playing && endpoint?.State == DeviceState.Active)
                return now + healthCheckMs;

            CloseAudio();
            using var devices = new MMDeviceEnumerator();
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (TryOpenHaptics(device))
                    return now + healthCheckMs;
            }
        }
        catch (Exception e) when (DeviceError(e))
        {
            CloseAudio();
            Trace.WriteLine($"DualSense haptics endpoint check: {e}");
        }
        return now + retryMs;
    }

    private void Initialize(HidStream stream)
    {
        read = new byte[stream.Device.GetMaxInputReportLength()];
        write = new byte[stream.Device.GetMaxOutputReportLength()];
        bt = read.Length >= 78 && write.Length >= 78;
        stream.ReadTimeout = 15;
        stream.WriteTimeout = 150;
        var firmware = Feature(stream, 0x20, 64);
        legacy = stream.Device.ProductID == 0x0ce6
            && firmware != null
            && BinaryPrimitives.ReadUInt16LittleEndian(firmware.AsSpan(44)) is > 0 and < 0x224;
        var tracker = new PadMotion(Feature(stream, 5, 41)); // Also requests full reports on Bluetooth.
        lock (controller.Gate)
        {
            motion = tracker;
            initialized = true;
            dirty = true;
        }
        sequence = 0;
        start = Environment.TickCount64;
        last = start;
        nextAudio = start + 1000;
        released = !bt;
    }

    public bool TryOpen()
    {
        stream = OpenPad();
        return stream != null;
    }

    public bool Update(long now)
    {
        if (stream == null)
            return false;
        if (!initialized)
        {
            Initialize(stream);
            now = Environment.TickCount64;
        }

        if (!bt && now >= nextAudio)
            nextAudio = RetryAudio(now);

        bool send;
        lock (controller.Gate)
        {
            FlushFallback(now);
            bool release = !released && now - start >= 1100;
            send = dirty || controller.MotorDirty || release;
            if (send)
            {
                Output(write, bt, sequence++, release, false);
                released |= release;
                dirty = release;
                controller.MotorDirty = false;
            }
        }
        if (send)
            stream.Write(write);

        int n;
        try
        {
            n = stream.Read(read, 0, read.Length);
        }
        catch (TimeoutException) when (now - last < 2000)
        {
            return true;
        }
        if (n == 0)
            return false;

        last = Environment.TickCount64;
        lock (controller.Gate)
            Decode(read.AsSpan(0, n));
        return true;
    }

    public void Disconnect()
    {
        using var current = stream;
        stream = null;
        try
        {
            if (current != null && initialized)
            {
                lock (controller.Gate)
                    Output(write, bt, sequence, false, true);
                current.Write(write);
            }
        }
        catch (Exception e) when (DeviceError(e))
        {
            Trace.WriteLine(e.Message);
        }
        finally
        {
            lock (controller.Gate)
            {
                initialized = false;
                ClearFallback();
                controller.ResetInput();
            }
            CloseAudio();
        }
    }

    internal void ResetContacts()
    {
        contacts[0] = -1;
        contacts[1] = -1;
    }

    private void Finger(int slot, ReadOnlySpan<byte> data, ref Touch touch)
    {
        int contact = data[0];
        if (contact >= 128)
        {
            contacts[slot] = touch.Id = -1;
            return;
        }
        if (contact != contacts[slot])
            touch.Id = controller.AllocateId();
        contacts[slot] = contact;
        int x = data[1] | ((data[2] & 15) << 8);
        int y = (data[2] >> 4) | (data[3] << 4);
        touch = controller.Position(touch.Id, x / 1919f, y / 1079f);
    }

    internal static uint Crc(byte prefix, ReadOnlySpan<byte> bytes)
    {
        static uint Update(uint value, byte b)
        {
            value ^= b;
            for (int i = 0; i < 8; i++)
                value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0);
            return value;
        }
        uint crc = Update(uint.MaxValue, prefix);
        foreach (byte b in bytes)
            crc = Update(crc, b);
        return ~crc;
    }

    internal void FlushFallback(long now)
    {
        if (tick == 0 || now < tick)
            return;
        int sum = 0;
        for (int i = 0; i < 3 && packets.TryDequeue(out int value); i++)
            sum += value;
        int strength = sum / 3;
        byte motor = (byte)(strength >> 8);
        if (strength != 0 || fallback)
            controller.Rumble(motor, motor);
        fallback = strength != 0;
        tick = fallback || packets.Count != 0 ? now + 30 - (now - tick) % 30 : 0;
    }

    internal void Haptics(ReadOnlySpan<byte> data)
    {
        var samples = MemoryMarshal.Cast<byte, short>(data);
        if (buffer != null)
        {
            if (buffer.BufferedBytes > quad.Length * 6)
                ClearAudio();
            Expand(samples);
            buffer.AddSamples(quad);
        }
        else if (controller.RumbleGain > 0)
        {
            int value = controller.HapticStrength(samples);
            if (value == 0)
                return;
            if (packets.Count == 6)
                packets.Dequeue();
            packets.Enqueue(value);
            if (tick == 0)
                tick = Environment.TickCount64 + 30;
        }
    }

    internal void Expand(ReadOnlySpan<short> samples)
    {
        var output = MemoryMarshal.Cast<byte, short>(quad.AsSpan());
        int offset = 0;
        for (int i = 0; i < samples.Length; i += 2)
        {
            int l = (int)Math.Clamp(samples[i] * hapticGain, -32768, 32767);
            int r = (int)Math.Clamp(samples[i + 1] * hapticGain, -32768, 32767);
            for (int j = 1; j <= 16; j++, offset += 4)
            {
                output[offset + 2] = (short)(previousLeft + (l - previousLeft) * j / 16);
                output[offset + 3] = (short)(previousRight + (r - previousRight) * j / 16);
            }
            previousLeft = l;
            previousRight = r;
        }
    }

    internal void Output(Span<byte> packet, bool bt, int sequence, bool releaseLights, bool stop)
    {
        byte left = controller.Left;
        byte right = controller.Right;
        byte rumbleLevel = controller.RumbleLevel;
        bool motorDirty = controller.MotorDirty;
        packet.Clear();
        packet[0] = bt ? (byte)0x31 : (byte)2;
        if (bt)
        {
            packet[1] = (byte)((sequence & 15) << 4);
            packet[2] = 0x10;
        }
        Span<byte> effect = packet.Slice(bt ? 3 : 1, 47);
        effect[0] = 0x0c;
        effect[1] = 0x43;
        effect[36] = (byte)(
            (
                triggerLevel switch
                {
                    0 => 0xf0,
                    3 => 0x90,
                    2 => 0x60,
                    _ => 0,
                }
            )
            | (
                rumbleLevel switch
                {
                    0 => 15,
                    3 => 3,
                    2 => 2,
                    _ => 0,
                }
            )
        );
        if (motorDirty || stop)
        {
            // Return control to the audio actuators when compatibility rumble stops.
            if (!stop && (right | left) != 0)
            {
                effect[0] |= (byte)(legacy ? 3 : 2);
                effect[2] = legacy ? (byte)(right >> 1) : right;
                effect[3] = legacy ? (byte)(left >> 1) : left;
            }
            else
                effect[0] |= 1;
            if (!legacy)
                effect[38] = 4;
        }
        if (muted && !stop)
        {
            effect[8] = 1;
            effect[9] = 8;
        }
        if (!stop && triggerLevel != 0 && triggers != null)
        {
            effect[10] = triggers[1];
            triggers.AsSpan(12, 10).CopyTo(effect[11..]);
            effect[21] = triggers[0];
            triggers.AsSpan(2, 10).CopyTo(effect[22..]);
        }
        else
            effect[10] = effect[21] = 5;
        if (releaseLights || stop)
            effect[1] |= 8;
        else
        {
            if (color != null)
            {
                effect[1] |= 4;
                color.CopyTo(effect[44..]);
            }
            if (player >= 0)
            {
                effect[1] |= 0x10;
                effect[43] = player switch
                {
                    0 => 4,
                    1 => 10,
                    2 => 21,
                    3 => 27,
                    4 => 31,
                    _ => 0,
                };
            }
        }
        if (bt)
            BinaryPrimitives.WriteUInt32LittleEndian(packet[74..], Crc(0xa2, packet[..74]));
    }

    internal void Decode(ReadOnlySpan<byte> report)
    {
        ref State input = ref controller.Input;
        if (report.IsEmpty)
            return;
        bool bt = report[0] == 0x31;
        if (bt && (report.Length < 78 || Crc(0xa1, report[..74]) != BinaryPrimitives.ReadUInt32LittleEndian(report[74..])))
            return;
        if (!bt && (report[0] != 1 || report.Length < 10))
            return;
        bool simple = !bt && report.Length != 64;
        var data = report[(bt ? 2 : 1)..];
        var buttons = data[(simple ? 4 : 7)..];
        int hat = buttons[0] & 15;
        ReadOnlySpan<byte> directions = [64, 96, 32, 160, 128, 144, 16, 80];
        int b =
            (hat < 8 ? directions[hat] : 0)
            | ((buttons[0] >> 5) & 3)
            | ((buttons[0] & 16) >> 2)
            | ((buttons[0] & 128) >> 4);
        b |=
            ((buttons[1] & 3) << 8)
            | ((buttons[1] & 192) << 4)
            | ((buttons[1] & 16) << 9)
            | ((buttons[1] & 32) << 7)
            | ((buttons[2] & 1) << 15)
            | ((buttons[2] & 2) << 13);
        input.Buttons = (uint)b;
        controller.Mic = !simple && (buttons[2] & 4) != 0;
        static short Axis(byte value) => (short)(value * 257 - 32768);
        input.LeftX = Axis(data[0]);
        input.LeftY = Axis(data[1]);
        input.RightX = Axis(data[2]);
        input.RightY = Axis(data[3]);
        input.L2 = data[simple ? 7 : 4];
        input.R2 = data[simple ? 8 : 5];
        if (simple)
            return;
        Finger(0, data[32..], ref input.First);
        Finger(1, data[36..], ref input.Second);
        motion.Sample(data[15..], ref input);
    }

    internal void SetHapticGain(float haptic)
    {
        hapticGain = float.IsFinite(haptic) ? Math.Clamp(haptic, 0, 2) : 1;
        if (controller.RumbleGain == 0)
            ClearFallback();
    }

    internal void Muted(bool muted)
    {
        lock (controller.Gate)
        {
            if (this.muted != muted)
                dirty = true;
            this.muted = muted;
        }
    }

    internal void Event(int kind, ReadOnlySpan<byte> data)
    {
        switch (kind)
        {
            case 3 when data.Length == 120 && initialized && controller.RumbleLevel != 0:
                Haptics(data);
                return;

            case 5 when data.Length == 22:
                triggers = data.ToArray();
                break;

            case 6 when data.Length == 3:
                color = data.ToArray();
                break;

            case 7 when data.Length == 1:
                triggerLevel = data[0];
                break;

            case 8 when data.Length == 1:
                if (controller.RumbleLevel == 0)
                {
                    ClearFallback();
                    ClearAudio();
                }
                break;

            case 9 when data.Length == 1:
                player = data[0];
                break;

            case 10 when data.IsEmpty:
                if (initialized)
                    motion.Reset();
                return;

            default:
                return;
        }
        dirty = true;
    }
}