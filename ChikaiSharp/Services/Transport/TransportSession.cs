using ChikaiSharp.Models;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal sealed class TransportSession : IDisposable
{
    private readonly Invoke invoke;
    private readonly ControlChannel control;
    private readonly ControllerFeedback feedback;
    private readonly double lossLimit;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly Lock lifetime = new();

    private bool finished;
    private bool disposed;
    private long nextReport;

    private MediaSession? Stream { get; init; }

    private ControlSession? Commands { get; init; }

    internal ControlChannel Control => control;

    internal double Bitrate => Stream?.Bitrate ?? 0;

    internal ulong Lost => Stream?.Lost ?? 0;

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

    private int Call(Step step, int value = 0)
    {
        return invoke(step, [], value);
    }

    private int Send(Step step, ReadOnlySpan<byte> packet)
    {
        return invoke(step, packet, 0);
    }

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
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or SocketException or OperationCanceledException)
        {
            Trace.WriteLine($"控制连接循环终止: {ex.GetType().Name}");
        }
        finally
        {
            control.AbortWorker();
        }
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

    private void WaitUntil(long due)
    {
        int delay = (int)Math.Clamp(due - Environment.TickCount64, 0, 5000);
        if (delay > 0)
            control.Datagrams.Changed.WaitOne(delay);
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

    private void Run()
    {
        var mediaOpen = false;
        var negotiated = false;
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
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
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

    private static void ReleaseChannels(ControlChannel channel, ControlSession? commands, MediaSession? stream)
    {
        using var ownedChannel = channel;
        using var ownedCommands = commands;
        stream?.Dispose();
    }

    internal static TransportSession Open(
        SessionRequest request,
        byte[] registration,
        byte[] key,
        bool ps5,
        VideoSettings settings,
        SessionOptions options,
        WindowsVideoSession? video,
        Action<int, ReadOnlySpan<byte>, int> output,
        Action<int, string?> notify,
        PsnSession? remote)
    {
        var channel = new ControlChannel(request.Address)
        {
            PromptPin = retry => notify((int)SessionEvent.Pin, retry ? "incorrect" : null),
        };
        ControlSession? commands = null;
        MediaSession? stream = null;
        try
        {
            remote?.Attach(channel);
            commands = new ControlSession(channel, request.Target, request.Nonce, registration, key, notify)
            {
                Codec = settings.Codec switch
                {
                    "h265_hdr" => 2,
                    "h265" => 1,
                    _ => 0,
                },
            };
            int resolution = Array.IndexOf(VideoSettings.Resolutions, settings.Resolution) + 1;
            stream = new MediaSession(
                channel,
                commands,
                ps5,
                resolution,
                settings.FPS,
                settings.Rate,
                options.RequestIdr,
                video == null ? null : (video.Receiver, video.Callback),
                output,
                notify,
                remote);
            return new TransportSession(stream.Invoke, channel, ps5, options.Loss)
            {
                Stream = stream,
                Commands = commands,
            };
        }
        catch
        {
            ReleaseChannels(channel, commands, stream);
            throw;
        }
    }

    internal TransportSession(Invoke invoke, ControlChannel control, bool ps5, double lossLimit)
    {
        this.invoke = invoke;
        this.control = control;
        this.lossLimit = lossLimit;
        feedback = new ControllerFeedback(ps5);
        control.Datagrams.Feedback = feedback;
        worker = Task.Factory.StartNew(
            Run,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    internal int Microphone(byte[] packet, int length)
    {
        return Stream?.Microphone(packet, length) ?? -1;
    }

    internal void Submit(in ControllerState state)
    {
        if (feedback.Update(state))
            control.Datagrams.Changed.Set();
    }

    internal int Command(ControlSession.UiCommand command, ReadOnlySpan<byte> payload = default)
    {
        if (Commands == null)
            return -1;
        try
        {
            Commands.Command((int)command, payload);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Trace.WriteLine($"LAN command {command}: {ex.GetType().Name}");
            return -1;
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
        try
        {
            worker.GetAwaiter().GetResult();
        }
        finally
        {
            stop.Dispose();
            // Only Open owns the channels; injected workers borrow them.
            if (Stream != null)
                ReleaseChannels(control, Commands, Stream);
        }
    }

    internal delegate int Invoke(Step step, ReadOnlySpan<byte> data, int value);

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
}