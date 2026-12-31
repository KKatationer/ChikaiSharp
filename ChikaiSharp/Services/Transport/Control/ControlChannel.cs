using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ChikaiSharp.Services;

internal sealed class ControlChannel(string address, int port = 9295) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Lock sendLock = new();
    private readonly Queue<byte[]> outbound = new();
    private readonly AutoResetEvent commands = new(false);
    private readonly byte[] frames = new byte[512];
    private readonly byte[] incoming = new byte[512];
    private readonly object startupLock = new();

    private int buffered;
    private volatile bool closing;
    private volatile bool failed;
    private volatile Socket? socket;
    private PsnRudp? remote;
    private Task<int>? pendingRead;
    private bool awaitingPin;
    private bool ready;
    private bool switched;
    private bool displayPending;
    private bool displayBlocked;
    private Startup startup;
    private long deadline = Environment.TickCount64 + 10_000;

    internal DatagramTransport Datagrams { get; } = new(address);

    internal bool IsRemote => remote != null;

    internal bool Failed => failed;

    internal Action<bool>? PromptPin
    {
        get; init;
    }

    internal delegate int ProcessPacket(TransportSession.Step step, ReadOnlySpan<byte> packet);

    private bool Transition(Startup next, Action<int, string?>? fallback = null)
    {
        bool retry;
        lock (startupLock)
        {
            if (startup is Startup.Aborted or Startup.Ready)
                return false;

            if (next == Startup.Verifying && startup != Startup.Prompt)
                return false;

            if (next == Startup.Prompt && startup == Startup.Prompt)
                return false;

            retry = startup == Startup.Verifying;
            startup = next;
            if (next == Startup.Verifying)
                deadline = Environment.TickCount64 + 10_000;

            Monitor.PulseAll(startupLock);
        }
        if (next == Startup.Prompt)
        {
            if (PromptPin != null)
                PromptPin(retry);
            else
                fallback?.Invoke(2, retry ? "incorrect" : null);
        }
        return true;
    }

    internal void Attach(PsnRudp transport)
    {
        if (socket != null || remote != null)
            throw new InvalidOperationException("控制通道已绑定。");
        remote = transport;
    }

    internal void Disconnect() => socket?.Shutdown(SocketShutdown.Both);

    internal bool MarkReady() => Transition(Startup.Ready);

    internal void RequestPin(Action<int, string?> status) => Transition(Startup.Prompt, status);

    internal void Cancel()
    {
        Transition(Startup.Aborted);
        remote?.Stop();
        stop.Cancel();
    }

    internal void StopWorker()
    {
        lock (outbound)
            closing = true;
        if (socket == null)
            Cancel();
        commands.Set();
    }

    internal void Queue(int type, ReadOnlySpan<byte> payload)
    {
        lock (outbound)
        {
            if (closing || failed || outbound.Count >= 64 || (uint)type > ushort.MaxValue)
                throw new InvalidOperationException("控制发送队列不可用。");

            if (type == 0x8004 && (payload.Length != 4 || !Transition(Startup.Verifying)))
                throw new InvalidOperationException("登录状态不接受 PIN。");

            var packet = new byte[payload.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)type);
            payload.CopyTo(packet.AsSpan(2));
            outbound.Enqueue(packet);
            commands.Set();
        }
    }

    internal void Pump(ProcessPacket process)
    {
        var connection = socket ?? throw new InvalidOperationException("控制握手未建立连接。");
        while (!failed)
        {
            while (buffered >= 8)
            {
                int length = ControlProtocol.FrameSize(frames.AsSpan(0, buffered), out int type);
                if (length == 0)
                    break;

                BinaryPrimitives.WriteUInt16BigEndian(frames.AsSpan(6), (ushort)type);
                if (process(TransportSession.Step.ControlReceive, frames.AsSpan(6, length - 6)) != 0)
                    throw new IOException("控制消息处理失败。");

                buffered -= length;
                frames.AsSpan(length, buffered).CopyTo(frames);
                if (failed)
                    return;
            }

            while (true)
            {
                byte[]? packet;
                lock (outbound)
                {
                    if (!outbound.TryDequeue(out packet))
                    {
                        if (closing)
                            return;
                        break;
                    }
                }
                try
                {
                    if (process(TransportSession.Step.ControlSend, packet) != 0)
                        throw new IOException("控制命令发送失败。");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(packet);
                }
            }

            remote?.Tick();
            var destination = incoming.AsMemory(0, frames.Length - buffered);
            pendingRead ??= remote?.ReceiveAsync(destination, stop.Token) ?? connection.ReceiveAsync(destination, SocketFlags.None, stop.Token).AsTask();
            if (WaitHandle.WaitAny([commands, ((IAsyncResult)pendingRead).AsyncWaitHandle], remote == null ? Timeout.Infinite : 100) != 1)
                continue;

            using var read = pendingRead;
            pendingRead = null;
            int count = read.GetAwaiter().GetResult();
            if (count == 0)
                throw new EndOfStreamException("控制连接已断开。");

            incoming.AsSpan(0, count).CopyTo(frames.AsSpan(buffered));
            buffered += count;
        }
    }

    internal void AbortWorker()
    {
        failed = true;
        remote?.Stop();
        Transition(Startup.Aborted);
        commands.Set();
        Datagrams.Changed.Set();
    }

    internal bool AwaitReady()
    {
        lock (startupLock)
        {
            while (startup is not (Startup.Ready or Startup.Aborted))
            {
                if (startup == Startup.Prompt)
                {
                    Monitor.Wait(startupLock);
                    continue;
                }

                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    startup = Startup.Aborted;
                    return false;
                }

                Monitor.Wait(startupLock, (int)remaining);
            }
            return startup == Startup.Ready;
        }
    }

    internal async Task<(int Header, int Received)> OpenAsync(byte[] request, byte[] response, int timeoutMs = 5000)
    {
        if (remote != null)
        {
            byte[] reply = await remote.Exchange(request, true, stop.Token).ConfigureAwait(false);
            int end = reply.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
            if (end < 4 || reply.Length > response.Length || reply.Length - end > frames.Length)
                throw new InvalidDataException("PSN 控制应答无效。");

            reply.CopyTo(response, 0);
            buffered = reply.Length - end;
            reply.AsSpan(end).CopyTo(frames);
            socket = remote.Socket;
            return (end, reply.Length);
        }

        var endpoint = new IPEndPoint(IPAddress.Parse(address), port);
        for (int attempt = 0; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(timeoutMs);

            var token = deadline.Token;
            var candidate = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await candidate.ConnectAsync(endpoint, token).ConfigureAwait(false);
                using var stream = new NetworkStream(candidate, ownsSocket: false);
                await stream.WriteAsync(request, token).ConfigureAwait(false);

                int used = 0;
                while (used < response.Length)
                {
                    int count = await stream.ReadAsync(response.AsMemory(used), token).ConfigureAwait(false);
                    if (count == 0)
                        throw new EndOfStreamException("主机提前关闭了控制连接。");

                    used += count;
                    int end = response.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
                    if (end < 0)
                        continue;

                    token.ThrowIfCancellationRequested();

                    buffered = used - end - 4;
                    if (buffered > frames.Length)
                        throw new InvalidDataException("控制首包过长。");

                    response.AsSpan(end + 4, buffered).CopyTo(frames);
                    socket = candidate;
                    return (end + 4, used);
                }
                throw new InvalidDataException("控制应答头过长。");
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                if (attempt != 0)
                    throw new TimeoutException("控制连接超时。");
            }
            finally
            {
                if (socket != candidate)
                    candidate.Dispose();
            }
        }
    }

    internal Decision Message(int type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case 0x33:
                if (ready)
                    return Decision.Ignore;

                if (payload.Length is < 25 or > 79)
                    return Decision.Invalid;

                foreach (byte b in payload[1..])
                    if (!char.IsAsciiLetterOrDigit((char)b))
                        return Decision.Invalid;

                ready = true;
                awaitingPin = false;
                return Decision.Ready;

            case 0xfe:
                return Decision.Heartbeat;

            case 0x04:
                if (ready)
                    return Decision.Invalid;

                awaitingPin = true;
                return Decision.Prompt;

            case 0x05:
                if (payload.IsEmpty)
                    return Decision.Invalid;

                if (payload[0] == 0)
                    awaitingPin = false;

                if (IsRemote && !ready && payload is [0])
                    return Decision.LoggedIn;

                return payload[0] == 1 && awaitingPin ? Decision.Prompt : Decision.Ignore;

            case 0x01:
                if (payload.IsEmpty)
                    return Decision.Invalid;

                if (payload[0] == 1)
                    displayPending = true;
                else if (payload[0] == 0 && !displayBlocked)
                {
                    displayPending = false;
                    return Decision.Show;
                }

                return Decision.Ignore;

            case 0x16:
                if (payload.Length < 2)
                    return Decision.Invalid;

                if (payload[0] == 1 && payload[1] == 0xff)
                    displayBlocked = false;
                else if (displayPending && !displayBlocked)
                {
                    displayBlocked = true;
                    return Decision.Hide;
                }
                return Decision.Ignore;

            case 0x34:
                if (switched)
                    return Decision.Ignore;

                remote?.ConfirmSwitch();
                switched = true;
                return Decision.Switch;

            case 0x21 or 0x24 or 0x22:
                return Decision.Keyboard;

            default:
                return Decision.Ignore;
        }
    }

    internal (byte[]? ServerType, bool Prohibit) Open(int target, ReadOnlySpan<byte> fields, int capacity = 512)
    {
        if (socket != null)
            throw new InvalidOperationException("控制连接已建立。");

        var request = ControlProtocol.Request(remote?.Peer.Address ?? IPAddress.Parse(address), remote?.Peer.Port ?? port, target, fields);
        var reply = new byte[capacity];
        try
        {
            var (end, _) = OpenAsync(request, reply).GetAwaiter().GetResult();
            return ControlProtocol.ParseResponse(reply.AsSpan(0, end));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(request);
            CryptographicOperations.ZeroMemory(reply);
        }
    }

    internal void Send(ushort type, ReadOnlySpan<byte> payload)
    {
        var connection = socket ?? throw new InvalidOperationException("控制通道尚未连接。");
        byte[] packet = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, payload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), type);
        payload.CopyTo(packet.AsSpan(8));
        lock (sendLock)
        {
            if (remote != null)
            {
                stop.Token.ThrowIfCancellationRequested();
                remote.Send(packet);
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(5000);
            int sent = 0;
            while (sent < packet.Length)
            {
                int written = connection
                    .SendAsync(packet.AsMemory(sent), SocketFlags.None, timeout.Token)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                if (written == 0)
                    throw new EndOfStreamException("控制连接已断开。");
                sent += written;
            }
        }
    }

    public void Dispose()
    {
        Cancel();

        Datagrams.Dispose();
        commands.Dispose();

        while (outbound.TryDequeue(out var packet))
        {
            CryptographicOperations.ZeroMemory(packet);
        }
        CryptographicOperations.ZeroMemory(frames);

        if (remote == null)
            socket?.Dispose();

        if (pendingRead != null)
        {
            try
            {
                pendingRead.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException or InvalidDataException)
            {
                Trace.WriteLine($"控制接受停止: {ex.GetType().Name}");
            }
            pendingRead.Dispose();
        }
        stop.Dispose();
    }

    private enum Startup
    {
        Connecting,
        Prompt,
        Verifying,
        Ready,
        Aborted,
    }

    internal enum Decision
    {
        Ignore,
        Ready,
        Heartbeat,
        Prompt,
        Hide,
        Show,
        Switch,
        Keyboard,
        Invalid,
        LoggedIn,
    }
}