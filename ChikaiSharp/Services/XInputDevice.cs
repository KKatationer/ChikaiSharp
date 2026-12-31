using System.Diagnostics;
using System.Runtime.InteropServices;
using State = ChikaiSharp.Services.ControllerFeedback.State;

namespace ChikaiSharp.Services;

internal sealed class XInputDevice(ControllerService controller) : IControllerDevice
{
    private int slot = -1;
    private bool extended = true;
    private const int WindowMs = 30;
    private byte pendingPeak;
    private byte hapticMotor;
    internal long NextHapticTick { get; private set; }

    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint GetStateEx(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputSetState(int slot, ref uint motors);

    public bool TryOpen()
    {
        for (int i = 0; i < 4; i++)
        {
            if (ReadXbox(i, out _))
            {
                slot = i;
                return true;
            }
        }
        return false;
    }

    private bool ReadXbox(int index, out Xbox value)
    {
        if (extended)
        {
            try
            {
                // Includes Guide.
                return GetStateEx(index, out value) == 0;
            }
            catch (EntryPointNotFoundException)
            {
                extended = false;
            }
        }
        return XInputGetState(index, out value) == 0;
    }

    public bool Update(long now)
    {
        if (!ReadXbox(slot, out Xbox value))
            return false;

        uint motors;
        lock (controller.Gate)
        {
            controller.Input = MapXbox(value);
            motors = TakeMotors(now);
        }
        if (motors != uint.MaxValue)
            WriteMotors(motors);

        Thread.Sleep(4);
        return true;
    }

    private void WriteMotors(uint motors)
    {
        uint result = XInputSetState(slot, ref motors);
        if (result != 0)
            Trace.WriteLine($"XInputSetState failed: slot={slot}, error={result}");
    }

    internal void ClearHaptics()
    {
        if (hapticMotor != 0 && controller.MotorEnd == 0)
            controller.MotorDirty = true;
        pendingPeak = 0;
        hapticMotor = 0;
        NextHapticTick = 0;
    }

    internal void Haptics(ReadOnlySpan<byte> data, long now)
    {
        var samples = MemoryMarshal.Cast<byte, short>(data);
        int strength = controller.HapticStrength(samples);
        if (strength == 0)
            return;

        // Keep short impulses without building a playback backlog.
        if (NextHapticTick == 0 || now >= NextHapticTick + WindowMs)
        {
            ClearHaptics();
            NextHapticTick = now + WindowMs;
        }
        pendingPeak = Math.Max(pendingPeak, (byte)(strength >> 8));
    }

    internal uint TakeMotors(long now)
    {
        if (controller.MotorEnd != 0 && now >= controller.MotorEnd)
            controller.Rumble(0, 0);

        if (NextHapticTick != 0 && now >= NextHapticTick)
        {
            byte next = now < NextHapticTick + WindowMs ? pendingPeak : (byte)0;
            if (controller.MotorEnd == 0 && next != hapticMotor)
                controller.MotorDirty = true;
            hapticMotor = next;
            pendingPeak = 0;
            NextHapticTick = next == 0 ? 0 : NextHapticTick + WindowMs;
        }
        if (!controller.MotorDirty)
            return uint.MaxValue;

        uint scale = controller.RumbleLevel switch
        {
            0 => 0,
            3 => 85,
            2 => 128,
            _ => 256,
        };
        controller.MotorDirty = false;
        if (controller.MotorEnd == 0)
        {
            uint speed = hapticMotor * scale;
            return speed | (speed << 16);
        }
        return (controller.Left * scale) | (controller.Right * scale << 16);
    }

    public void Disconnect()
    {
        lock (controller.Gate)
            ClearHaptics();
        if (slot < 0)
            return;

        WriteMotors(0);
        slot = -1;
    }

    internal static State MapXbox(Xbox value)
    {
        State s = State.Idle;
        ReadOnlySpan<int> bits = [12, 13, 14, 15, 2, 3, 0, 1, 8, 9, 6, 7, 4, 5, -1, 10];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] >= 0 && (value.Buttons & (1 << bits[i])) != 0)
                s.Buttons |= 1u << i;
        }
        s.L2 = value.Left;
        s.R2 = value.Right;
        s.LeftX = value.LX;
        s.LeftY = (short)~value.LY;
        s.RightX = value.RX;
        s.RightY = (short)~value.RY;
        return s;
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