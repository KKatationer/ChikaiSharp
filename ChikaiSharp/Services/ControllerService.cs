using State = ChikaiSharp.Services.ControllerFeedback.State;
using Touch = ChikaiSharp.Services.ControllerFeedback.Touch;

namespace ChikaiSharp.Services;

internal sealed class ControllerService : IDisposable
{
    private readonly bool ps5;
    private readonly Action<string> error;
    private readonly AudioUnits hapticUnits;
    private readonly Touch[] pointers = [new Touch { Id = -1 }, new Touch { Id = -1 }];
    private readonly XInputDevice xinput;
    private IControllerDevice? active;
    private volatile bool stopping;
    private Thread? worker;
    private bool previousMic;
    private int nextId;

    internal DualSenseDevice DualSense { get; }
    internal Lock Gate { get; } = new();
    internal State Input = State.Idle;
    internal bool Mic { get; set; }
    internal byte RumbleLevel { get; private set; } = 1;
    internal float RumbleGain { get; private set; } = 1;
    internal byte Left { get; private set; }
    internal byte Right { get; private set; }
    internal long MotorEnd { get; private set; }
    internal bool MotorDirty { get; set; }

    internal ControllerService(bool ps5, Action<string> error)
    {
        this.ps5 = ps5;
        this.error = error;
        DualSense = new DualSenseDevice(this);
        xinput = new XInputDevice(this);
        hapticUnits = new AudioUnits(true, unit => Event(3, unit));
    }

    private void Run()
    {
        long scan = 0;
        try
        {
            while (!stopping)
            {
                long now = Environment.TickCount64;
                if (active != DualSense && now >= scan)
                {
                    scan = now + 500;
                    if (DualSense.TryOpen())
                    {
                        Disconnect();
                        active = DualSense;
                    }
                    else if (active == null && xinput.TryOpen())
                    {
                        ActivateXInput();
                    }
                }

                if (active == null)
                {
                    Thread.Sleep(40);
                    continue;
                }

                try
                {
                    if (active.Update(now))
                        continue;
                }
                catch (Exception e) when (active == DualSense && DualSenseDevice.DeviceError(e))
                {
                    if (!stopping)
                        error($"DualSense: {e.Message}");
                }

                if (active == xinput)
                    scan = 0;
                Disconnect();
            }
        }
        catch (Exception e) when (DualSenseDevice.DeviceError(e))
        {
            if (!stopping)
                error($"ControllerService: {e.Message}");
        }
        finally
        {
            Disconnect();
        }
    }

    internal XInputDevice ActivateXInput()
    {
        lock (Gate)
        {
            active = xinput;
            return xinput;
        }
    }

    internal void Disconnect()
    {
        var device = active;
        lock (Gate)
            active = null;
        device?.Disconnect();
        if (device == DualSense)
            return;

        lock (Gate)
            ResetInput();
    }

    internal void ResetInput()
    {
        Mic = false;
        previousMic = false;
        Input = State.Idle;
        DualSense.ResetContacts();
        Rumble(0, 0);
        MotorDirty = false;
    }

    internal sbyte AllocateId()
    {
        sbyte id;
        do
        {
            id = (sbyte)(nextId++ & 127);
        }
        while (id == pointers[0].Id || id == pointers[1].Id || id == Input.First.Id || id == Input.Second.Id);
        return id;
    }

    internal Touch Position(sbyte id, float x, float y)
    {
        return new Touch
        {
            Id = id,
            X = (ushort)(Math.Clamp(x, 0, 1) * (ps5 ? 1919 : 1920)),
            Y = (ushort)(Math.Clamp(y, 0, 1) * (ps5 ? 1079 : 942)),
        };
    }

    internal State Poll(bool touchpadPressed, int focus, out bool toggleMic)
    {
        lock (Gate)
        {
            if (!stopping && worker == null)
            {
                worker = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "ControllerService",
                };
                worker.Start();
            }
            return Merge(touchpadPressed, focus, out toggleMic);
        }
    }

    internal State Merge(bool pressed, int focus, out bool toggleMic)
    {
        toggleMic = focus == 1 && Mic && !previousMic;
        previousMic = Mic;
        if (focus is not (1 or 3))
        {
            pointers[0].Id = pointers[1].Id = -1;
            DualSense.ResetContacts();
            Input.First.Id = Input.Second.Id = -1;
            return State.Idle;
        }

        State result = Input;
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

        lock (Gate)
        {
            ref Touch touch = ref pointers[slot];
            if (down)
                touch = Position(touch.Id < 0 ? AllocateId() : touch.Id, x, y);
            else
                touch.Id = -1;
        }
    }

    internal void ResetHaptics()
    {
        hapticUnits.Reset();
        lock (Gate)
            xinput.ClearHaptics();
    }

    internal void ReceiveHaptics(ReadOnlySpan<byte> bytes, int layout)
    {
        hapticUnits.Receive(bytes, layout);
    }

    internal void Rumble(byte left, byte right)
    {
        Left = left;
        Right = right;
        MotorDirty = true;
        MotorEnd = (left | right) == 0 ? 0 : Environment.TickCount64 + 5000;
    }

    internal void Gains(float haptic, float rumble)
    {
        lock (Gate)
        {
            RumbleGain = float.IsFinite(rumble) ? Math.Clamp(rumble, 0, 5) : 1;
            DualSense.SetHapticGain(haptic);
            if (RumbleGain == 0)
                xinput.ClearHaptics();
        }
    }

    internal int HapticStrength(ReadOnlySpan<short> samples)
    {
        int left = 0;
        int right = 0;
        for (int i = 0; i < samples.Length; i += 2)
        {
            left += Math.Abs((int)samples[i]);
            right += Math.Abs((int)samples[i + 1]);
        }

        int amplitude = 2 * Math.Max(left, right) / 30;
        int scaled = (int)Math.Min(amplitude * RumbleGain, 65535);
        return amplitude <= 100 || scaled == 0 ? 0 : Math.Max(scaled, 512);
    }

    internal void Muted(bool muted)
    {
        DualSense.Muted(muted);
    }

    internal void Event(int kind, ReadOnlySpan<byte> data)
    {
        lock (Gate)
        {
            if (stopping)
                return;

            if (kind == 3 && active == xinput)
            {
                if (data.Length == 120 && RumbleLevel != 0 && RumbleGain > 0)
                    xinput.Haptics(data, Environment.TickCount64);
                return;
            }

            if (kind == 4)
            {
                if (data.Length == 2 && RumbleLevel != 0)
                    Rumble(data[0], data[1]);
                return;
            }

            if (kind == 8 && data.Length == 1)
            {
                RumbleLevel = data[0];
                if (RumbleLevel == 0)
                {
                    xinput.ClearHaptics();
                    Rumble(0, 0);
                }
                else if (MotorEnd != 0 || active == xinput)
                    MotorDirty = true;
            }

            DualSense.Event(kind, data);
        }
    }

    public void Dispose()
    {
        lock (Gate)
            stopping = true;

        if (worker != Thread.CurrentThread)
            worker?.Join();
    }
}