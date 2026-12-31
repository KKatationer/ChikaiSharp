using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Op = ChikaiSharp.Services.ControlProtocol.Command;

namespace ChikaiSharp.Services;

internal sealed class ControlSession(ControlChannel control, int target, byte[] nonce, byte[] reg, byte[] key, Action<int, string?> status) : IDisposable
{
    private readonly byte[] registration = reg.Length == 16 && reg[0] != 0 ? [.. reg] : throw new ArgumentException("注册凭据无效。", nameof(reg));
    private readonly ControlCipher crypt = new(target, nonce, key);
    private readonly Lock commandLock = new();

    private bool micConnected;
    private bool opened;
    private bool disposed;
    private bool initialized;
    private ulong outgoing;
    private ulong incoming;

    // H264 = 0, HEVC = 1, HDR = 2
    internal int Codec { get; init; }

    internal byte? ServerType { get; private set; }

    internal string SessionId { get; private set; } = string.Empty;

    internal byte[] HandshakeKey { get; } = RandomNumberGenerator.GetBytes(16);

    internal bool StreamSwitchReceived { get; private set; }

    internal byte[] LaunchKey(byte[] data)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return crypt.Transform(0, new byte[data.Length], true);
    }

    internal int Step(TransportSession.Step step, ReadOnlySpan<byte> packet)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            switch (step)
            {
                case TransportSession.Step.Control when !opened && packet.IsEmpty:
                    Open();
                    opened = true;
                    return 0;

                case TransportSession.Step.StopControl:
                    control.StopWorker();
                    return 0;

                case TransportSession.Step.ControlReceive or TransportSession.Step.ControlSend:
                    if (!opened || packet.Length is < 2 or > 65537)
                        throw new InvalidDataException("控制消息长度或状态无效。");

                    ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
                    if (step == TransportSession.Step.ControlSend)
                        Send(type, packet[2..]);
                    else
                        Receive(type, packet[2..]);
                    return 0;

                default:
                    return -1;
            }
        }
        catch (Exception ex) when (ex is IOException
        or InvalidDataException
        or SocketException
        or OperationCanceledException
        or InvalidOperationException
        or ArgumentException
        or TimeoutException
        or CryptographicException
        or FormatException)
        {
            Trace.WriteLine($"LAN Ctrl {step}: {ex.GetType().Name}");
            control.AbortWorker();
            return -1;
        }
    }

    private void Open()
    {
        if (Codec is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(Codec));

        var did = new byte[32];
        Convert.FromHexString("00180000000700400080").CopyTo(did, 0);
        RandomNumberGenerator.Fill(did.AsSpan(10, 16));

        var fields = new byte[target == 1000100 ? 66 : target == 1000 ? 62 : 58];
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
        for (int i = 0;
            ControlProtocol.Write(Op.Initialize, ControlProtocol.Features.DualSense, i, buffer, out int message, out int length) != 0;
            i++)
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
                case ControlChannel.Decision.Ready:
                    SessionId = Encoding.ASCII.GetString(payload.AsSpan(1));
                    InitializeDevices();
                    break;

                case ControlChannel.Decision.LoggedIn:
                    InitializeDevices();
                    break;

                case ControlChannel.Decision.Heartbeat:
                    Send(0x1fe, []);
                    break;

                case ControlChannel.Decision.Prompt:
                    control.RequestPin(status);
                    break;

                case ControlChannel.Decision.Hide:
                    status(8, null);
                    break;

                case ControlChannel.Decision.Show:
                    status(9, null);
                    break;

                case ControlChannel.Decision.Switch:
                    StreamSwitchReceived = true;
                    break;

                case ControlChannel.Decision.Keyboard: // Disabled in the Windows session profile.
                case ControlChannel.Decision.Ignore:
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
                if (payload.Length != 4 || payload.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0)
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
        ControlProtocol.Write(op, ControlProtocol.Features.None, 0, buffer, out int type, out int length);
        control.Queue(type, buffer[..length]);
    }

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

    internal enum UiCommand
    {
        Home = 1,
        Standby,
        ConnectMic,
        MuteMic,
        UnmuteMic,
        LoginPin,
    }
}