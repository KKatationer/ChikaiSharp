using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;

namespace ChikaiSharp.Services;

// LAN and PSN share the same managed worker and shutdown order.
internal sealed class LocalSession : IDisposable
{
    internal enum Step
    {
        Control,
        StopControl,
        Probe,
        OpenMedia,
        Status,
        Big,
        StreamInfo,
        Connected,
        Message,
        Feedback,
        Congestion,
        CloseMedia,
        Cancel,
        Finished,
        ControlReceive,
        ControlSend,
    }

    internal delegate int Invoke(Step step, ReadOnlySpan<byte> data, int value);
    private readonly Invoke invoke;
    private readonly LocalControl control;
    private readonly ControllerFeedback feedback;
    private readonly double lossLimit;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly Task worker;
    private readonly object lifetime = new object();
    private bool finished;
    private bool disposed;
    private long nextReport;
    internal int FeedbackPackets
    {
        get; private set;
    }
    internal int Heartbeats
    {
        get; private set;
    }
    internal string? Failure
    {
        get; private set;
    }

    internal LocalSession(Invoke invoke, LocalControl control, bool ps5, double lossLimit)
    {
        this.invoke = invoke;
        this.control = control;
        this.lossLimit = lossLimit;
        feedback = new ControllerFeedback(ps5);
        control.Datagrams.Feedback = feedback;
        worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private int Call(Step step, int value = 0) => invoke(step, [], value);

    private int Send(Step step, ReadOnlySpan<byte> packet) => invoke(step, packet, 0);

    private void Require(Step step, int value = 0)
    {
        stop.Token.ThrowIfCancellationRequested();
        int result = Call(step, value);
        if (result != 0)
            throw new IOException($"会话步骤 {step} 失败：{result}");
    }

    private void ControlLoop()
    {
        try
        {
            Require(Step.Control);
            control.Pump(Send);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Trace.WriteLine("控制连接已取消。");
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or InvalidDataException
                        or InvalidOperationException
                        or System.Net.Sockets.SocketException
                        or OperationCanceledException
            )
        {
            Trace.WriteLine($"Control ended: {ex.GetType().Name}");
        }
        finally
        {
            control.AbortWorker();
        }
    }

    private void Run()
    {
        bool mediaOpen = false,
            negotiated = false;
        Task? controller = null;
        try
        {
            // Older PS4 firmware needs a short delay after the initial HTTP request.
            if (stop.Token.WaitHandle.WaitOne(10))
                return;
            controller = Task.Factory.StartNew(ControlLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!control.AwaitReady())
                throw new IOException("控制连接未就绪。");
            stop.Token.ThrowIfCancellationRequested();
            int probe = Call(Step.Probe);
            if (probe < -1)
                throw new IOException("PSN 数据连接失败。");
            if (controller.IsCompleted)
                throw new IOException("探测期间控制连接已断开。");
            Require(Step.OpenMedia, probe);
            mediaOpen = true;
            nextReport = Environment.TickCount64 + 200;
            WaitForPhase(Step.OpenMedia);
            negotiated = true;
            Require(Step.Big);
            WaitForPhase(Step.Big);
            Require(Step.StreamInfo);
            WaitForPhase(Step.StreamInfo);
            Require(Step.Connected);
            Pump();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Trace.WriteLine("局域网会话已取消。");
        }
        catch (Exception ex)
            when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            if (!stop.IsCancellationRequested)
            {
                Failure = ex.Message;
                Trace.WriteLine(Failure);
            }
        }
        finally
        {
            if (mediaOpen)
            {
                if (negotiated && Send(Step.Message, MediaMessages.Disconnect) != 0)
                    Trace.WriteLine("局域网媒体断开消息发送失败。");
                Call(Step.CloseMedia);
            }
            if (controller != null)
            {
                control.StopWorker();
                Call(Step.StopControl);
                controller.GetAwaiter().GetResult();
            }
            lock (lifetime)
            {
                finished = true;
                Call(Step.Finished, mediaOpen ? 2 : 1);
            }
        }
    }

    private void WaitForPhase(Step phase)
    {
        long deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();
            int result = Call(Step.Status);
            if (result == 1)
                return;
            if (control.Failed || result < 0)
                throw new IOException($"媒体协商中断：{phase}");
            long now = Environment.TickCount64;
            if (now >= deadline)
                throw new TimeoutException($"媒体协商超时：{phase}");
            Report(now);
            WaitUntil(Math.Min(deadline, nextReport));
        }
    }

    private void WaitUntil(long due)
    {
        int delay = (int)Math.Clamp(due - Environment.TickCount64, 0, 5000);
        if (delay > 0)
            control.Datagrams.Changed.WaitOne(delay);
    }

    private void Report(long now)
    {
        if (now < nextReport)
            return;
        var report = control.Datagrams.Stats.Complete(lossLimit);
        Span<byte> counts = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(counts, report.Received);
        BinaryPrimitives.WriteUInt16LittleEndian(counts[2..], report.Lost);
        if (Send(Step.Congestion, counts) != 0)
            Trace.WriteLine("局域网拥塞报告发送失败。");
        nextReport = now + 200;
    }

    private void Pump()
    {
        Span<byte> packet = stackalloc byte[64];
        long heartbeat = Environment.TickCount64 + 1000;
        while (!stop.IsCancellationRequested)
        {
            if (control.Failed || Call(Step.Status) < 0)
                throw new IOException("控制或媒体通道已断开。");
            long now = Environment.TickCount64;
            Report(now);
            if (now >= heartbeat)
            {
                if (Send(Step.Message, MediaMessages.Heartbeat) != 0)
                    Trace.WriteLine("媒体心跳发送失败。");
                else
                    Heartbeats++;
                heartbeat = now + 1000;
            }
            int size = feedback.Next(packet, now, out long due);
            if (size > 0)
            {
                if (Send(Step.Feedback, packet[..size]) != 0)
                    Trace.WriteLine("手柄反馈发送失败。");
                else
                    FeedbackPackets++;
            }
            WaitUntil(Math.Min(due, Math.Min(nextReport, heartbeat)));
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed)
                return;
            disposed = true;
            if (!finished)
            {
                stop.Cancel();
                Call(Step.Cancel);
                control.Datagrams.Changed.Set();
            }
        }
        worker.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
