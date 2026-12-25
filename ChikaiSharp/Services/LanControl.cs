// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Op = ChikaiSharp.Services.ControlCommands.Command;

namespace ChikaiSharp.Services;

internal sealed class LanControl(LocalControl control, int target, byte[] nonce, byte[] reg, byte[] key, Action<int, string?> status) : IDisposable
{
    internal enum UiCommand
    {
        Home = 1,
        Standby,
        ConnectMic,
        MuteMic,
        UnmuteMic,
        LoginPin,
    }

    private readonly byte[] registration =
        reg.Length == 16 && reg[0] != 0
            ? reg.ToArray()
            : throw new ArgumentException("注册凭据无效。", nameof(reg));
    private readonly LanControlCrypt crypt = new LanControlCrypt(target, nonce, key);
    private readonly object commandLock = new object();
    private bool micConnected;
    private bool opened;
    private bool disposed;
    private bool initialized;
    private ulong outgoing;
    private ulong incoming;

    internal int Codec
    {
        get; init;
    } // H264 = 0, HEVC = 1, HDR = 2
    internal byte? ServerType
    {
        get; private set;
    }
    internal string SessionId { get; private set; } = string.Empty;
    internal byte[] HandshakeKey { get; } = RandomNumberGenerator.GetBytes(16);
    internal bool StreamSwitchReceived
    {
        get; private set;
    }

    // Independent of both Ctrl counters. Caller XORs the result with the NUL-terminated JSON.
    internal byte[] LaunchKey(byte[] data)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return crypt.Transform(0, new byte[data.Length], true);
    }

    internal int Step(LocalSession.Step step, ReadOnlySpan<byte> packet)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            switch (step)
            {
                case LocalSession.Step.Control when !opened && packet.IsEmpty:
                    Open();
                    opened = true;
                    return 0;
                case LocalSession.Step.StopControl:
                    control.StopWorker();
                    return 0;
                case LocalSession.Step.ControlReceive or LocalSession.Step.ControlSend:
                    if (!opened || packet.Length is < 2 or > 65537)
                        throw new InvalidDataException("控制消息长度或状态无效。");
                    ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
                    if (step == LocalSession.Step.ControlSend)
                        Send(type, packet[2..]);
                    else
                        Receive(type, packet[2..]);
                    return 0;
                default:
                    return -1;
            }
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or InvalidDataException
                        or SocketException
                        or OperationCanceledException
                        or InvalidOperationException
                        or ArgumentException
                        or TimeoutException
                        or CryptographicException
                        or FormatException
            )
        {
            System.Diagnostics.Trace.WriteLine($"LAN Ctrl {step}: {ex.GetType().Name}");
            control.AbortWorker();
            return -1;
        }
    }

    private void Open()
    {
        if (Codec is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(Codec));
        byte[] did = new byte[32];
        Convert.FromHexString("00180000000700400080").CopyTo(did, 0);
        RandomNumberGenerator.Fill(did.AsSpan(10, 16));
        byte[] fields = new byte[
            target == 1000100 ? 66
            : target == 1000 ? 62
            : 58
        ];
        try
        {
            crypt.Transform(outgoing++, registration, true).CopyTo(fields, 0);
            crypt.Transform(outgoing++, did, true).CopyTo(fields, 16);
            crypt.Transform(outgoing++, "Win10.0.0\0"u8, true).CopyTo(fields, 48);
            if (target >= 1000)
                crypt.Transform(outgoing++, new byte[4], true).CopyTo(fields, 58);
            if (target == 1000100)
                crypt.Transform(outgoing++, [(byte)(Codec + 1), 0, 0, 0], true).CopyTo(fields, 62);

            var (server, prohibit) = control.Open(target, fields);
            if (control.IsRemote && target == 1000100)
                outgoing++;
            if (server != null)
            {
                byte model = crypt.Transform(incoming++, server, false)[0];
                if (model > 2 || (model == 2) != (target == 1000100))
                    throw new InvalidDataException("主机类型与会话不匹配。");
                ServerType = model;
            }
            if (prohibit)
                status(8, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(did);
            CryptographicOperations.ZeroMemory(fields);
            CryptographicOperations.ZeroMemory(registration);
        }
    }

    private void Send(ushort type, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            control.Send(type, []);
        else
        {
            ulong counter = outgoing++;
            if (control.IsRemote && type == 0x8004)
                counter--;
            control.Send(type, crypt.Transform(counter, payload, true));
        }
    }

    private void InitializeDevices()
    {
        if (initialized)
            return;
        Span<byte> buffer = stackalloc byte[16];
        for (
            int i = 0;
            ControlCommands.Write(Op.Initialize, ControlCommands.Features.DualSense, i, buffer, out int message, out int length) != 0;
            i++
        )
            Send((ushort)message, buffer[..length]);
        initialized = true;
        if (!control.MarkReady())
            throw new OperationCanceledException();
    }

    private void Receive(ushort type, ReadOnlySpan<byte> encrypted)
    {
        byte[] payload = encrypted.IsEmpty ? [] : crypt.Transform(incoming++, encrypted, false);
        try
        {
            switch (control.Message(type, payload))
            {
                case LocalControl.Decision.Ready:
                    SessionId = Encoding.ASCII.GetString(payload.AsSpan(1));
                    InitializeDevices();
                    break;
                case LocalControl.Decision.LoggedIn:
                    InitializeDevices();
                    break;
                case LocalControl.Decision.Heartbeat:
                    Send(0x1fe, []);
                    break;
                case LocalControl.Decision.Prompt:
                    control.RequestPin(status);
                    break;
                case LocalControl.Decision.Hide:
                    status(8, null);
                    break;
                case LocalControl.Decision.Show:
                    status(9, null);
                    break;
                case LocalControl.Decision.Switch:
                    StreamSwitchReceived = true;
                    break;
                case LocalControl.Decision.Keyboard: // Disabled in the Windows session profile.
                case LocalControl.Decision.Ignore:
                    break;
                default:
                    throw new InvalidDataException("控制消息无效。");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    internal void Command(int command, ReadOnlySpan<byte> payload)
    {
        lock (commandLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (command == (int)UiCommand.LoginPin)
            {
                if (
                    payload.Length != 4
                    || payload.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0
                )
                    throw new ArgumentException("登录 PIN 必须为四位数字。", nameof(payload));
                control.Queue(0x8004, payload);
                return;
            }
            if (!payload.IsEmpty || command is < 1 or > 5)
                throw new ArgumentException("控制命令无效。");
            var op = (Op)command;
            if (op is Op.ConnectMic or Op.MuteMic or Op.UnmuteMic)
            {
                if (!micConnected)
                {
                    Queue(Op.ConnectMic);
                    micConnected = true;
                }
                if (op == Op.ConnectMic)
                    return;
            }
            Queue(op);
        }
    }

    private void Queue(Op op)
    {
        Span<byte> buffer = stackalloc byte[16];
        ControlCommands.Write(op, ControlCommands.Features.None, 0, buffer, out int type, out int length);
        control.Queue(type, buffer[..length]);
    }

    // LocalSession joins the control and media workers before releasing their shared secrets.
    public void Dispose()
    {
        lock (commandLock)
        {
            disposed = true;
            crypt.Dispose();
            CryptographicOperations.ZeroMemory(registration);
            CryptographicOperations.ZeroMemory(HandshakeKey);
            SessionId = string.Empty;
        }
    }
}
