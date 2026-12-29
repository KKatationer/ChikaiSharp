using ChikaiSharp.Models;
using SharpGen.Runtime;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice;

namespace ChikaiSharp.Services;

internal sealed class WindowsVideoSession : IAsyncDisposable
{
    private readonly record struct Input(byte[] Data, uint Width, uint Height, WindowsCodec Codec);

    private readonly BlockingCollection<Input> queue = new(24);
    private readonly CancellationTokenSource stop = new();
    private readonly Action<string> failed;
    private readonly Task worker;
    private readonly Lazy<Task> shutdown;
    private readonly Lock gate = new();

    private volatile bool stopping;
    private volatile VideoCrop? crop;
    private volatile WindowsCodec codec;
    private string? error;
    private Input nextProfile;

    internal VideoPacketReceiver Receiver { get; } = new();

    internal Sample Callback { get; }

    internal int Pending
    {
        get
        {
            lock (gate)
                return stopping ? 0 : queue.Count;
        }
    }

    internal WindowsCodec Codec => codec;

    internal string CodecName => codec switch
    {
        WindowsCodec.Hdr10 => "HEVC HDR10",
        WindowsCodec.Hevc => "HEVC",
        _ => "H.264",
    };

    internal delegate (bool Accepted, string? Failure) Sample(ReadOnlySpan<byte> data, uint width, uint height, int codec);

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

    private IEnumerable<ReadOnlyMemory<byte>> Samples(Input profile, CancellationToken token)
    {
        bool first = true;
        while (true)
        {
            var sample = queue.Take(token);
            if (sample.Width != 0)
            {
                nextProfile = sample;
                yield break;
            }

            if (sample.Codec != profile.Codec)
                throw new InvalidOperationException("视频编码已改变，但未收到对应的参数头。");

            if (first)
            {
                byte[] combined = [.. profile.Data, .. sample.Data];
                first = false;
                yield return combined;
            }
            else
                yield return sample.Data;
        }
    }

    private void Decode(nint window, uint fps, bool sync, Action<uint, uint> resized, Action presented)
    {
        try
        {
            var token = stop.Token;
            nextProfile = queue.Take(token);
            while (!token.IsCancellationRequested)
            {
                var profile = nextProfile;
                if (profile.Width == 0 || profile.Height == 0)
                    throw new InvalidOperationException("没有收到视频分辨率和参数头。");

                codec = profile.Codec;
                resized(profile.Width, profile.Height);

                RawRect Source()
                {
                    var current = crop;
                    return current != null && current.Width == profile.Width && current.Height == profile.Height
                        ? current.Rect
                        : new RawRect(0, 0, (int)profile.Width, (int)profile.Height);
                }

                WindowsVideo.Play(
                    window,
                    profile.Width,
                    profile.Height,
                    fps,
                    Samples(profile, token),
                    token,
                    presented,
                    Source,
                    sync,
                    profile.Codec);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The decoder may still be waiting for the first profile.
        }
        catch (Exception ex) when (ex is SharpGenException
            or COMException
            or InvalidOperationException
            or ArgumentException
            or DllNotFoundException
            or EntryPointNotFoundException)
        {
            if (!stop.IsCancellationRequested)
                Fail($"Windows {CodecName} 视频失败 (0x{ex.HResult:X8})：{ex.Message}");
        }
    }

    private (bool Accepted, string? Failure) Receive(ReadOnlySpan<byte> data, uint width, uint height, int negotiatedCodec)
    {
        if (stopping)
            return (false, null);

        if (Volatile.Read(ref error) is { } reason)
            return (false, reason);

        if (data.Length is 0 or > 4194304 ||
            (width == 0) != (height == 0) ||
            width > 4096 ||
            height > 4096 ||
            negotiatedCodec is not (0 or 1 or 2))
            return (false, Fail($"视频参数无效：编码 {negotiatedCodec}，尺寸 {width}×{height}，长度 {data.Length} 字节。"));

        var bytes = data.ToArray();
        var format = negotiatedCodec switch
        {
            2 => WindowsCodec.Hdr10,
            1 => WindowsCodec.Hevc,
            _ => WindowsCodec.H264,
        };

        lock (gate)
        {
            if (stopping)
                return (false, null);

            if (queue.TryAdd(new Input(bytes, width, height, format)))
                return (true, null);
        }
        return (false, Fail($"Windows 视频解码队列已满（{queue.BoundedCapacity} 帧），请检查显卡驱动或降低串流分辨率。"));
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
            queue.Dispose();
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