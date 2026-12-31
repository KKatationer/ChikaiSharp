using ChikaiSharp.Models;
using SharpGen.Runtime;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice;

namespace ChikaiSharp.Services;

internal sealed class WindowsVideoSession : IAsyncDisposable
{
    private readonly VideoBuffer queue = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Action<string> failed;
    private readonly Task worker;
    private readonly Lazy<Task> shutdown;
    private readonly Lock gate = new();

    private volatile bool stopping;
    private volatile VideoCrop? crop;
    private volatile WindowsCodec codec;
    private string? error;
    private WindowsCodec? inputCodec;

    internal VideoPacketReceiver Receiver { get; } = new();

    internal Sample Callback { get; }

    internal int Pending => stopping ? 0 : queue.Pending;

    internal long Skipped => queue.Skipped;

    internal string? RecoveryStatus => !queue.Stalled ? null : queue.Receiving ? "正在自动恢复画面…" : "正在等待视频数据…";

    internal WindowsCodec Codec => codec;

    internal string CodecName => codec switch
    {
        WindowsCodec.Hdr10 => "HEVC HDR10",
        WindowsCodec.Hevc => "HEVC",
        _ => "H.264",
    };

    internal readonly record struct Submission(bool Accepted, string? Failure = null, bool RequestIdr = false);

    internal delegate Submission Sample(ReadOnlySpan<byte> data, uint width, uint height, int codec, ushort index = 0);

    internal WindowsVideoSession(nint window, uint fps, bool sync, Action<uint, uint> resized, Action presented, Action<string> failed)
    {
        if (window == 0)
            throw new InvalidOperationException("无法创建 Windows 视频窗口。");

        this.failed = failed;
        Callback = Receive;
        shutdown = new Lazy<Task>(StopCoreAsync);
        worker = Task.Factory.StartNew(
            () => Decode(window, fps, sync, resized, presented),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private string Fail(string message)
    {
        var previous = Interlocked.CompareExchange(ref error, message, null);
        if (previous != null)
            return previous;

        Trace.WriteLine(message);
        failed(message);
        return message;
    }

    private void Decode(nint window, uint fps, bool sync, Action<uint, uint> resized, Action presented)
    {
        try
        {
            var token = stop.Token;
            using var wake = token.Register(queue.Wake);
            int delay = 250;
            while (!token.IsCancellationRequested)
            {
                var profile = queue.WaitHeader(token);
                token.ThrowIfCancellationRequested();

                codec = profile.Codec;
                resized(profile.Width, profile.Height);
                token.ThrowIfCancellationRequested();

                RawRect Source()
                {
                    var current = crop;
                    return current != null && current.Width == profile.Width && current.Height == profile.Height
                        ? current.Rect
                        : new RawRect(0, 0, (int)profile.Width, (int)profile.Height);
                }

                void Presented()
                {
                    delay = 250;
                    presented();
                }

                try
                {
                    WindowsVideo.Play(window, profile.Width, profile.Height, fps,
                        queue.Samples(profile, token), token, Presented, Source, sync, profile.Codec, queue);
                }
                catch (Exception ex) when (CanRetry(ex))
                {
                    token.ThrowIfCancellationRequested();
                    Trace.WriteLine($"Windows {CodecName} 视频异常 (0x{ex.HResult:X8})，{delay} ms 后重试：{ex.Message}");
                    queue.Reset();
                    if (token.WaitHandle.WaitOne(delay))
                        return;
                    delay = Math.Min(delay * 2, 5000);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The decoder may still be waiting for the first profile.
        }
        catch (Exception ex) when (ex is SharpGenException
            or COMException
            or NotSupportedException
            or InvalidOperationException
            or ArgumentException
            or DllNotFoundException
            or EntryPointNotFoundException)
        {
            if (!stop.IsCancellationRequested)
                Fail($"Windows {CodecName} 视频失败 (0x{ex.HResult:X8})：{ex.Message}");
        }
    }

    private static bool CanRetry(Exception error)
    {
        if (error is InvalidOperationException)
            return true;

        if (error is not (SharpGenException or COMException))
            return false;

        // Missing COM components, unsupported devices and incompatible media types need a configuration change.
        return unchecked((uint)error.HResult) is not
            (0x80040154 or 0x80004002 or 0x887A0004 or 0xC00D36B4 or 0xC00D36B9);
    }

    private Submission Receive(ReadOnlySpan<byte> data, uint width, uint height, int negotiatedCodec, ushort index)
    {
        if (stopping)
            return default;

        if (Volatile.Read(ref error) is { } reason)
            return new(false, reason);

        if (data.Length is 0 or > 4194304 ||
            (width == 0) != (height == 0) ||
            width > 4096 ||
            height > 4096 ||
            negotiatedCodec is not (0 or 1 or 2))
            return new(false, Fail($"视频参数无效：编码 {negotiatedCodec}，尺寸 {width}×{height}，长度 {data.Length} 字节。"));

        var format = negotiatedCodec switch
        {
            2 => WindowsCodec.Hdr10,
            1 => WindowsCodec.Hevc,
            _ => WindowsCodec.H264,
        };

        lock (gate)
        {
            if (stopping)
                return default;
            if (width != 0)
            {
                inputCodec = format;
                queue.Configure(new(data.ToArray(), width, height, format));
                return new(true);
            }
            if (inputCodec == format)
            {
                bool accepted = queue.Push(data, index, MediaSession.IsIntra(data, negotiatedCodec), Environment.TickCount64);
                return new(accepted, RequestIdr: !accepted);
            }
        }
        return new(false, Fail("没有收到对应的视频参数头。"));
    }

    private async Task StopCoreAsync()
    {
        lock (gate)
            stopping = true;

        stop.Cancel();
        try
        {
            await worker;
        }
        finally
        {
            stop.Dispose();
        }
    }

    internal void SetCrop(uint width, uint height, RawRect rect)
    {
        crop = new VideoCrop(width, height, rect);
    }

    internal Task StopAsync()
    {
        return shutdown.Value;
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }
}