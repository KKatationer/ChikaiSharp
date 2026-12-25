// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;

namespace ChikaiSharp.Services;

internal sealed class ControllerFeedback(bool ps5)
{
    internal struct Touch
    {
        internal ushort X;
        internal ushort Y;
        internal sbyte Id;
    }

    internal struct State
    {
        internal uint Buttons;
        internal byte L2;
        internal byte R2;
        internal short LeftX;
        internal short LeftY;
        internal short RightX;
        internal short RightY;
        internal Touch First;
        internal Touch Second;
        internal float Gx;
        internal float Gy;
        internal float Gz;
        internal float Ax;
        internal float Ay;
        internal float Az;
        internal float X;
        internal float Y;
        internal float Z;
        internal float W;

        internal static State Idle =>
            new()
            {
                First = new()
                {
                    Id = -1
                },
                Second = new()
                {
                    Id = -1
                },
                Ay = 1,
                W = 1,
            };
    }

    private static ReadOnlySpan<byte> ButtonCodes =>
        [
            0x88,
            0x89,
            0x8a,
            0x8b,
            0x82,
            0x83,
            0x80,
            0x81,
            0x84,
            0x85,
            0x8f,
            0x90,
            0x8c,
            0x8d,
            0x91,
            0x8e,
        ];
    private static ReadOnlySpan<int> RepeatAt => [20, 50, 100, 200];
    private readonly object gate = new object();
    private State previous = State.Idle;
    private readonly List<byte[]> history = new List<byte[]>(9);
    private readonly Queue<byte[]> queue = new Queue<byte[]>(64);
    private byte[]? last;
    private ushort stateSequence;
    private ushort historySequence;
    private long lastSent;
    private long nextState;
    private int repeat;
    private bool changed;
    internal int Dropped
    {
        get; private set;
    }

    internal bool Update(in State state)
    {
        lock (gate)
        {
            ushort before = historySequence;
            Buttons(previous.Buttons & ~state.Buttons, false);
            Contact(previous.First, state.First);
            Contact(previous.Second, state.Second);
            Buttons(state.Buttons & ~previous.Buttons, true);
            if (state.L2 != previous.L2)
                Push([0x80, 0x86, state.L2]);
            if (state.R2 != previous.R2)
                Push([0x80, 0x87, state.R2]);
            changed |=
                state.LeftX != previous.LeftX
                || state.LeftY != previous.LeftY
                || state.RightX != previous.RightX
                || state.RightY != previous.RightY
                || state.Gx != previous.Gx
                || state.Gy != previous.Gy
                || state.Gz != previous.Gz
                || state.Ax != previous.Ax
                || state.Ay != previous.Ay
                || state.Az != previous.Az
                || state.X != previous.X
                || state.Y != previous.Y
                || state.Z != previous.Z
                || state.W != previous.W;
            previous = state;
            return changed || before != historySequence;
        }
    }

    private void Buttons(uint bits, bool down)
    {
        for (int i = 0; i < ButtonCodes.Length; i++)
        {
            if ((bits & (1u << i)) == 0)
                continue;
            byte code = ButtonCodes[i];
            if (i < 10)
                Push([0x80, code, down ? (byte)255 : (byte)0]);
            else
                Push([0x80, (byte)(code + (down ? 32 : 0))]);
        }
    }

    private void Contact(Touch old, Touch current)
    {
        if (old.Id >= 0 && current.Id != old.Id)
            TouchEvent(old, false);
        if (current.Id >= 0 && (current.Id != old.Id || old.X != current.X || old.Y != current.Y))
            TouchEvent(current, true);
    }

    private void TouchEvent(Touch touch, bool down) =>
        Push([down ? (byte)0xd0 : (byte)0xc0, (byte)touch.Id, (byte)(touch.X >> 4), (byte)((touch.X << 4) | (touch.Y >> 8)), (byte)touch.Y,]);

    private void Push(byte[] item)
    {
        history.Insert(0, item);
        int size = 12;
        foreach (var entry in history)
            size += entry.Length;
        var packet = new byte[size];
        packet[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), historySequence++);
        packet[3] = (byte)(history.Count - 1);
        int offset = 12;
        foreach (var entry in history)
        {
            entry.CopyTo(packet, offset);
            offset += entry.Length;
        }
        if (history.Count > 8)
            history.RemoveAt(8);
        if (queue.Count == 64)
        {
            queue.Dequeue();
            Dropped++;
            System.Diagnostics.Trace.WriteLine("控制反馈队列已满，丢弃最旧的历史包。");
        }
        queue.Enqueue(packet);
    }

    // A retry must reproduce the original state and sequence number.
    internal int Next(Span<byte> packet, long now, out long due)
    {
        lock (gate)
        {
            due = now;
            if (changed || now >= nextState)
            {
                changed = false;
                nextState = now + 200;
                return FormatState(packet, previous, ps5, stateSequence++);
            }
            if (queue.TryDequeue(out var newest))
            {
                last = newest;
                repeat = 0;
                lastSent = now;
            }
            else if (last != null && repeat < RepeatAt.Length && now >= lastSent + RepeatAt[repeat])
                repeat++;
            else
            {
                due =
                    last != null && repeat < RepeatAt.Length
                        ? Math.Min(nextState, lastSent + RepeatAt[repeat])
                        : nextState;
                return 0;
            }
            last.AsSpan().CopyTo(packet);
            return last.Length;
        }
    }

    internal static int FormatState(Span<byte> packet, in State s, bool ps5, ushort sequence)
    {
        int size = ps5 ? 40 : 37;
        packet[..size].Clear();
        packet[0] = 6;
        BinaryPrimitives.WriteUInt16BigEndian(packet[1..], sequence);
        var body = packet[12..];
        body[0] = 0xa0;
        ReadOnlySpan<float> motion = [s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az];
        for (int i = 0; i < motion.Length; i++)
        {
            float limit = i < 3 ? 30 : 5;
            ushort scaled = (ushort)(
                65535 * (Math.Clamp(motion[i], -limit, limit) + limit) / (2 * limit)
            );
            BinaryPrimitives.WriteUInt16LittleEndian(body[(1 + 2 * i)..], scaled);
        }
        ReadOnlySpan<float> q = [s.X, s.Y, s.Z, s.W];
        int largest = 0;
        for (int i = 1; i < 4; i++)
            if (Math.Abs(q[i]) > Math.Abs(q[largest]))
                largest = i;
        uint packed = (uint)((largest << 1) | (q[largest] < 0 ? 1 : 0));
        double bound = Math.Sqrt(0.5);
        for (int i = 0; i < 3; i++)
        {
            float value = (float)(
                Math.Clamp((double)q[i < largest ? i : i + 1], -bound, bound) + bound
            );
            packed |= (uint)(float)(value * (511 / (2 * bound))) << (3 + 9 * i);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(body[13..], packed);
        BinaryPrimitives.WriteInt16BigEndian(body[17..], s.LeftX);
        BinaryPrimitives.WriteInt16BigEndian(body[19..], s.LeftY);
        BinaryPrimitives.WriteInt16BigEndian(body[21..], s.RightX);
        BinaryPrimitives.WriteInt16BigEndian(body[23..], s.RightY);
        if (ps5)
            body[27] = 1;
        return size;
    }
}
