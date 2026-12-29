using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using HidSharp;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using State = ChikaiSharp.Services.ControllerFeedback.State;
using Touch = ChikaiSharp.Services.ControllerFeedback.Touch;

namespace ChikaiSharp.Services;

internal sealed class WindowsPad : IDisposable
{
    private const Speakers HapticSpeakers = Speakers.FrontLeft | Speakers.FrontRight | Speakers.BackLeft | Speakers.BackRight;

    internal static readonly WaveFormatExtensible HapticFormat = new(48000, 16, 4, (int)HapticSpeakers);

    private readonly Lock gate = new();
    private readonly bool ps5;
    private readonly Action<string> error;
    private readonly AudioUnits hapticUnits;
    private readonly Queue<int> packets = new(6);
    private readonly Touch[] pointers = [new Touch { Id = -1 }, new Touch { Id = -1 }];
    private readonly int[] contacts = [-1, -1];
    private readonly byte[] quad = new byte[HapticFormat.AverageBytesPerSecond / 100];

    private volatile bool stopping;
    private Thread? worker;
    private State input = State.Idle;
    private bool mic;
    private bool previousMic;
    private bool dualSense;
    private int nextId;
    private bool extended = true;
    private float hapticGain = 1;
    private float rumbleGain = 1;
    private long tick;
    private bool fallback;
    private WasapiPlayer? audio;
    private MMDevice? endpoint;
    private BufferedWaveProvider? buffer;
    private int previousLeft;
    private int previousRight;
    private byte triggerLevel = 1;
    private byte rumbleLevel = 1;
    private byte left;
    private byte right;
    private bool muted = true;
    private bool motorDirty;
    private bool dirty;
    private bool legacy;
    private long motorEnd;
    private byte[]? triggers;
    private byte[]? color;
    private int player = -1;
    private PadMotion motion = new(null);

    internal ReadOnlySpan<byte> HapticBuffer => quad;

    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint GetStateEx(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputSetState(int slot, ref uint motors);

    private static IEnumerable<HidDevice> SonyPads() => DeviceList.Local.GetHidDevices(0x054c).Where(d => d.ProductID is 0x0ce6 or 0x0df2);

    private static bool DeviceError(Exception ex) => ex is IOException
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

    private sbyte AllocateId()
    {
        sbyte id;
        do
            id = (sbyte)(nextId++ & 127);
        while (
            id == pointers[0].Id
            || id == pointers[1].Id
            || id == input.First.Id
            || id == input.Second.Id
        );
        return id;
    }

    private Touch Position(sbyte id, float x, float y) =>
        new()
        {
            Id = id,
            X = (ushort)(Math.Clamp(x, 0, 1) * (ps5 ? 1919 : 1920)),
            Y = (ushort)(Math.Clamp(y, 0, 1) * (ps5 ? 1079 : 942)),
        };

    private bool ReadXbox(int slot, out Xbox value)
    {
        if (extended)
        {
            try
            {
                return GetStateEx(slot, out value) == 0;
            } // Includes Guide.
            catch (EntryPointNotFoundException)
            {
                extended = false;
            }
        }
        return XInputGetState(slot, out value) == 0;
    }

    private void Run()
    {
        int slot = -1;
        long scan = 0;
        try
        {
            while (!stopping)
            {
                long now = Environment.TickCount64;
                if (now >= scan)
                {
                    scan = now + 500;
                    using HidStream? stream = OpenPad();
                    if (stream != null)
                    {
                        Disconnect(ref slot);
                        try
                        {
                            RunHid(stream);
                        }
                        catch (Exception e) when (DeviceError(e))
                        {
                            if (!stopping)
                                error($"DualSense: {e.Message}");
                        }
                        finally
                        {
                            Disconnect(ref slot);
                        }
                        continue;
                    }
                    if (slot < 0)
                        for (int i = 0; i < 4; i++)
                            if (ReadXbox(i, out _))
                            {
                                slot = i;
                                break;
                            }
                }
                if (slot < 0)
                {
                    Thread.Sleep(40);
                    continue;
                }
                if (!ReadXbox(slot, out Xbox x))
                {
                    Disconnect(ref slot);
                    scan = 0;
                    continue;
                }
                uint motors;
                lock (gate)
                {
                    input = MapXbox(x);
                    if (motorEnd != 0 && now >= motorEnd)
                        Rumble(0, 0);
                    if (motorDirty)
                    {
                        uint scale = rumbleLevel switch
                        {
                            0 => 0,
                            3 => 85,
                            2 => 128,
                            _ => 256,
                        };
                        motors = (left * scale) | (right * scale << 16);
                        motorDirty = false;
                    }
                    else
                        motors = uint.MaxValue;
                }
                if (motors != uint.MaxValue)
                    XInputSetState(slot, ref motors);
                Thread.Sleep(4);
            }
        }
        catch (Exception e) when (DeviceError(e))
        {
            if (!stopping)
                error($"WindowsPad: {e.Message}");
        }
        finally
        {
            Disconnect(ref slot);
        }
    }

    private void ClearFallback()
    {
        if (fallback)
            Rumble(0, 0);
        fallback = false;
        packets.Clear();
        tick = 0;
    }

    private int Amplitude(int sum)
    {
        int amplitude = 2 * sum / 30;
        int scaled = (int)Math.Min(amplitude * rumbleGain, 65535);
        return amplitude <= 100 || scaled == 0 ? 0 : Math.Max(scaled, 512);
    }

    private void ClearAudio()
    {
        buffer?.ClearBuffer();
        previousLeft = previousRight = 0;
    }

    private void CloseAudio()
    {
        lock (gate)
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
            lock (gate)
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

    private void Rumble(byte l, byte r)
    {
        left = l;
        right = r;
        motorDirty = true;
        motorEnd = (l | r) == 0 ? 0 : Environment.TickCount64 + 5000;
    }

    private void RunHid(HidStream stream)
    {
        byte[] read = new byte[stream.Device.GetMaxInputReportLength()];
        byte[] write = new byte[stream.Device.GetMaxOutputReportLength()];
        bool bt = read.Length >= 78 && write.Length >= 78;
        stream.ReadTimeout = 15;
        stream.WriteTimeout = 150;
        var firmware = Feature(stream, 0x20, 64);
        legacy =
            stream.Device.ProductID == 0x0ce6
            && firmware != null
            && BinaryPrimitives.ReadUInt16LittleEndian(firmware.AsSpan(44)) is > 0 and < 0x224;
        var tracker = new PadMotion(Feature(stream, 5, 41)); // Also requests full reports on Bluetooth.
        lock (gate)
        {
            motion = tracker;
            dualSense = dirty = true;
        }
        int sequence = 0;
        long start = Environment.TickCount64,
            last = start,
            nextAudio = start + 1000;
        bool released = !bt;
        try
        {
            while (!stopping)
            {
                long now = Environment.TickCount64;
                if (!bt && now >= nextAudio)
                    nextAudio = RetryAudio(now);
                bool send;
                lock (gate)
                {
                    FlushFallback(now);
                    bool release = !released && now - start >= 1100;
                    send = dirty || motorDirty || release;
                    if (send)
                    {
                        Output(write, bt, sequence++, release, false);
                        released |= release;
                        dirty = release;
                        motorDirty = false;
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
                    continue;
                }
                if (n == 0)
                    break;
                last = Environment.TickCount64;
                lock (gate)
                    Decode(read.AsSpan(0, n));
            }
        }
        finally
        {
            lock (gate)
                Output(write, bt, sequence, false, true);
            try
            {
                stream.Write(write);
            }
            catch (Exception e) when (DeviceError(e))
            {
                Trace.WriteLine(e.Message);
            }
        }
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
            touch.Id = AllocateId();
        contacts[slot] = contact;
        int x = data[1] | ((data[2] & 15) << 8);
        int y = (data[2] >> 4) | (data[3] << 4);
        touch = Position(touch.Id, x / 1919f, y / 1079f);
    }

    internal static State MapXbox(Xbox value)
    {
        State s = State.Idle;
        ReadOnlySpan<int> bits = [12, 13, 14, 15, 2, 3, 0, 1, 8, 9, 6, 7, 4, 5, -1, 10];
        for (int i = 0; i < bits.Length; i++)
            if (bits[i] >= 0 && (value.Buttons & (1 << bits[i])) != 0)
                s.Buttons |= 1u << i;
        s.L2 = value.Left;
        s.R2 = value.Right;
        s.LeftX = value.LX;
        s.LeftY = (short)~value.LY;
        s.RightX = value.RX;
        s.RightY = (short)~value.RY;
        return s;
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

    internal WindowsPad(bool ps5, Action<string> error)
    {
        this.ps5 = ps5;
        this.error = error;
        hapticUnits = new AudioUnits(true, unit => Event(3, unit));
    }

    internal void ResetHaptics()
    {
        hapticUnits.Reset();
    }

    internal void ReceiveHaptics(ReadOnlySpan<byte> bytes, int layout)
    {
        hapticUnits.Receive(bytes, layout);
    }

    internal State Poll(bool touchpadPressed, int focus, out bool toggleMic)
    {
        lock (gate)
        {
            if (!stopping && worker == null)
            {
                worker = new Thread(Run) { IsBackground = true, Name = "WindowsPad" };
                worker.Start();
            }
            return Merge(touchpadPressed, focus, out toggleMic);
        }
    }

    internal State Merge(bool pressed, int focus, out bool toggleMic)
    {
        toggleMic = focus == 1 && mic && !previousMic;
        previousMic = mic;
        if (focus is not (1 or 3))
        {
            pointers[0].Id = pointers[1].Id = -1;
            contacts[0] = contacts[1] = -1;
            input.First.Id = input.Second.Id = -1;
            return State.Idle;
        }
        State result = input;
        if (focus == 1 && pressed)
            result.Buttons |= 1 << 14;
        if (pointers[0].Id >= 0)
            result.First = pointers[0];
        if (pointers[1].Id >= 0)
            result.Second = pointers[1];
        return result;
    }

    internal void Pointer(int slot, bool down, float x, float y)
    {
        if ((uint)slot >= 2)
            return;
        lock (gate)
        {
            ref Touch t = ref pointers[slot];
            if (!down)
                t.Id = -1;
            else
                t = Position(t.Id < 0 ? AllocateId() : t.Id, x, y);
        }
    }

    internal void Disconnect(ref int slot)
    {
        if (slot >= 0)
        {
            uint zero = 0;
            XInputSetState(slot, ref zero);
            slot = -1;
        }
        lock (gate)
        {
            dualSense = mic = previousMic = false;
            contacts[0] = contacts[1] = -1;
            input = State.Idle;
            ClearFallback();
            Rumble(0, 0);
            motorDirty = false;
        }
        CloseAudio();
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
            Rumble(motor, motor);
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
        else if (rumbleGain > 0)
        {
            int l = 0,
                r = 0;
            for (int i = 0; i < samples.Length; i += 2)
            {
                l += Math.Abs((int)samples[i]);
                r += Math.Abs((int)samples[i + 1]);
            }
            int value = Math.Max(Amplitude(l), Amplitude(r));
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
        if (report.IsEmpty)
            return;
        bool bt = report[0] == 0x31;
        if (
            bt
            && (
                report.Length < 78
                || Crc(0xa1, report[..74]) != BinaryPrimitives.ReadUInt32LittleEndian(report[74..])
            )
        )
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
        mic = !simple && (buttons[2] & 4) != 0;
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

    internal void Gains(float haptic, float rumble)
    {
        lock (gate)
        {
            hapticGain = float.IsFinite(haptic) ? Math.Clamp(haptic, 0, 2) : 1;
            rumbleGain = float.IsFinite(rumble) ? Math.Clamp(rumble, 0, 5) : 1;
            if (rumbleGain == 0)
                ClearFallback();
        }
    }

    internal void Muted(bool muted)
    {
        lock (gate)
        {
            if (this.muted != muted)
                dirty = true;
            this.muted = muted;
        }
    }

    internal void Event(int kind, ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (stopping)
                return;
            switch (kind)
            {
                case 3 when data.Length == 120 && dualSense && rumbleLevel != 0:
                    Haptics(data);
                    return;

                case 4 when data.Length == 2 && rumbleLevel != 0:
                    Rumble(data[0], data[1]);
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
                    rumbleLevel = data[0];
                    if (rumbleLevel == 0)
                    {
                        ClearFallback();
                        Rumble(0, 0);
                        ClearAudio();
                    }
                    else if (motorEnd != 0)
                        motorDirty = true;
                    break;

                case 9 when data.Length == 1:
                    player = data[0];
                    break;

                case 10 when data.IsEmpty:
                    if (dualSense)
                        motion.Reset();
                    return;

                default:
                    return;
            }
            dirty = true;
        }
    }

    public void Dispose()
    {
        lock (gate)
            stopping = true;
        if (worker != Thread.CurrentThread)
            worker?.Join();
    }

    internal struct Xbox
    {
        internal uint Packet;
        internal ushort Buttons;
        internal byte Left;
        internal byte Right;
        internal short LX;
        internal short LY;
        internal short RX;
        internal short RY;
    }
}
