using System.Net;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

// One receive worker per channel. A reorder deadline must not discard an outstanding read.
internal sealed class DatagramChannel : IDisposable
{
    private Task? worker;
    internal ReliableDatagrams Reliable { get; } = new();
    private long acknowledged;
    internal long Acknowledged => Interlocked.Read(ref acknowledged);

    internal int Ack(uint sequence, Span<uint> output)
    {
        int count = Reliable.Ack(sequence, output);
        Interlocked.Add(ref acknowledged, count);
        return count;
    }

    internal void Start(Action run)
    {
        if (worker != null)
            throw new InvalidOperationException("UDP 工作线程已经启动。");
        worker = Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private readonly Socket socket;
    private readonly bool borrowed;
    private readonly SocketAsyncEventArgs read = new SocketAsyncEventArgs();
    private readonly ManualResetEventSlim completed = new ManualResetEventSlim(false);
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private bool pending;
    private long sent;
    private long received;
    internal long Sent => Interlocked.Read(ref sent);
    internal long Received => Interlocked.Read(ref received);

    // PSN reuses the punched NAT mapping for probe and media. A probe must leave no pending read.
    internal DatagramChannel(Socket connected)
    {
        socket = connected;
        borrowed = true;
        read.SetBuffer(new byte[65535], 0, 65535);
    }

    internal DatagramChannel(IPEndPoint endpoint, bool dontFragment)
    {
        socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        bool opened = false;
        try
        {
            socket.ReceiveBufferSize = 2 * 1024 * 1024;
            if (endpoint.AddressFamily == AddressFamily.InterNetwork)
                socket.DontFragment = dontFragment;
            socket.Connect(endpoint);
            read.SetBuffer(new byte[65535], 0, 65535);
            read.Completed += (_, _) => completed.Set();
            opened = true;
        }
        finally
        {
            if (!opened)
                Dispose();
        }
    }

    internal int Send(ReadOnlySpan<byte> bytes)
    {
        int size = socket.Send(bytes, SocketFlags.None);
        if (size != bytes.Length)
            throw new SocketException((int)SocketError.MessageSize);
        Interlocked.Increment(ref sent);
        return size;
    }

    internal int Receive(Span<byte> destination, int timeoutMs)
    {
        if (stop.IsCancellationRequested)
            return LocalDatagrams.Canceled;
        if (borrowed)
        {
            long deadline = timeoutMs < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMs;
            do
            {
                int wait = (int)Math.Clamp(deadline - Environment.TickCount64, 0, 20);
                bool readable = socket.Poll(wait * 1000, SelectMode.SelectRead);
                if (stop.IsCancellationRequested)
                    return LocalDatagrams.Canceled;
                if (!readable)
                    continue;
                int size = socket.Receive(read.MemoryBuffer.Span, SocketFlags.None);
                if (size == 0 || size > destination.Length)
                    throw new SocketException((int)SocketError.MessageSize);
                read.MemoryBuffer.Span[..size].CopyTo(destination);
                Interlocked.Increment(ref received);
                return size;
            } while (Environment.TickCount64 < deadline);
            return LocalDatagrams.Timeout;
        }
        if (!pending)
        {
            completed.Reset();
            pending = socket.ReceiveAsync(read);
        }
        if (pending)
        {
            try
            {
                if (!completed.Wait(timeoutMs, stop.Token))
                    return LocalDatagrams.Timeout;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return LocalDatagrams.Canceled;
            }
            pending = false;
        }
        if (stop.IsCancellationRequested)
            return LocalDatagrams.Canceled;
        if (read.SocketError != SocketError.Success)
            throw new SocketException((int)read.SocketError);
        int count = read.BytesTransferred;
        if (count == 0 || count > destination.Length)
            throw new SocketException((int)SocketError.MessageSize);
        read.MemoryBuffer.Span[..count].CopyTo(destination);
        Interlocked.Increment(ref received);
        return count;
    }

    internal void Cancel() => stop.Cancel();

    private int disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stop.Cancel();
        // A managed callback can close its own channel. Never join the current task.
        if (worker != null && worker.Id == Task.CurrentId)
        {
            _ = worker.ContinueWith(_ => Release(), TaskScheduler.Default);
            return;
        }
        try
        {
            worker?.GetAwaiter().GetResult();
        }
        finally
        {
            Release();
        }
    }

    private void Release()
    {
        if (!borrowed)
            socket.Dispose();
        if (pending)
            completed.Wait();
        read.Dispose();
        completed.Dispose();
        stop.Dispose();
    }
}
