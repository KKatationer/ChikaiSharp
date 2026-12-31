using ChikaiSharp.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class XInputDevice(ControllerService controller) : IControllerDevice
{
    private const int WindowMs = 30;
    private const int PacketsPerWindow = 3;

    private readonly Queue<int> pendingStrengths = new(PacketsPerWindow);

    private int slot = -1;
    private bool extended = true;
    private bool hapticsActive;

    internal long NextHapticTick { get; private set; }

    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint GetStateEx(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(int slot, out Xbox state);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputSetState(int slot, ref uint motors);

    internal static ControllerState MapXbox(Xbox value)
    {
        var s = ControllerState.Idle;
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

    private void WriteMotors(uint motors)
    {
        uint result = XInputSetState(slot, ref motors);
        if (result != 0)
            Trace.WriteLine($"XInputSetState failed: slot={slot}, error={result}");
    }

    internal void ClearHaptics()
    {
        if (hapticsActive && controller.MotorEnd == 0)
            controller.MotorDirty = true;

        pendingStrengths.Clear();
        hapticsActive = false;
        NextHapticTick = 0;
    }

    internal void Haptics(ReadOnlySpan<byte> data, long now)
    {
        var samples = MemoryMarshal.Cast<byte, short>(data);
        int strength = controller.HapticStrength(samples);
        if (strength == 0)
            return;

        if (NextHapticTick == 0 || now >= NextHapticTick + WindowMs)
        {
            ClearHaptics();
            NextHapticTick = now + WindowMs;
        }
        pendingStrengths.Enqueue(strength);
    }

    internal uint? TakeMotors(long now)
    {
        if (controller.MotorEnd != 0 && now >= controller.MotorEnd)
            controller.Rumble(0, 0);

        if (NextHapticTick != 0 && now >= NextHapticTick)
        {
            if (now >= NextHapticTick + WindowMs)
                pendingStrengths.Clear();

            int sum = 0;
            for (int i = 0; i < PacketsPerWindow && pendingStrengths.TryDequeue(out int strength); i++)
                sum += strength;

            uint speed = (uint)(sum / PacketsPerWindow);
            bool write = speed != 0 || hapticsActive;
            hapticsActive = speed != 0;
            NextHapticTick = hapticsActive ? NextHapticTick + WindowMs : 0;
            if (write)
            {
                // A haptic write replaces the previous rumble, including its timeout.
                controller.Rumble(0, 0);
                controller.MotorDirty = false;
                return speed | (speed << 16);
            }
        }

        if (!controller.MotorDirty)
            return null;

        uint scale = controller.RumbleLevel switch
        {
            0 => 0,
            3 => 85,
            2 => 128,
            _ => 256,
        };
        controller.MotorDirty = false;
        return (controller.Left * scale) | (controller.Right * scale << 16);
    }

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

    public void Disconnect()
    {
        lock (controller.Gate)
            ClearHaptics();

        if (slot < 0)
            return;

        WriteMotors(0);
        slot = -1;
    }

    public bool Update(long now)
    {
        if (!ReadXbox(slot, out Xbox value))
            return false;

        uint? motors;
        lock (controller.Gate)
        {
            controller.Input = MapXbox(value);
            motors = TakeMotors(now);
        }

        if (motors.HasValue)
            WriteMotors(motors.Value);

        Thread.Sleep(4);
        return true;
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