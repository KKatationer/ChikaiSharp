using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ChikaiSharp.Models;
using Vortice;

namespace ChikaiSharp.Services;

internal sealed class WindowsVideoSession
{
    internal delegate int Sample(ReadOnlySpan<byte> data, uint width, uint height, int codec);

    private readonly record struct Input(byte[] Data, uint Width, uint Height, WindowsCodec Codec);

    private readonly BlockingCollection<Input> queue = new BlockingCollection<Input>(24);
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly Action<string> failed;
    private readonly Task worker;
    private volatile VideoCrop? crop;
    private int error;
    private Input nextProfile;
    private volatile WindowsCodec codec;

    internal Sample Callback
    {
        get;
    }

    internal int Pending => queue.Count;
    internal WindowsCodec Codec => codec;

    internal string CodecName => codec switch
    {
        WindowsCodec.Hdr10 => "HEVC HDR10",
        WindowsCodec.Hevc => "HEVC",
        _ => "H.264",
    };

    internal WindowsVideoSession(nint window, uint fps, bool sync, Action<uint, uint> resized, Action presented, Action<string> failed)
    {
        if (window == 0)
            throw new InvalidOperationException("无法创建 Windows 视频窗口。");
        this.failed = failed;
        Callback = Receive;
        worker = Task.Factory.StartNew(() =>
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
                        return
                            current != null
                            && current.Width == profile.Width
                            && current.Height == profile.Height
                            ? current.Rect
                            : new RawRect(0, 0, (int)profile.Width, (int)profile.Height);
                    }
                    WindowsVideo.Play(window, profile.Width, profile.Height, fps, Samples(profile, token), token, presented, Source, sync, profile.Codec);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
                when (ex
                        is SharpGen.Runtime.SharpGenException
                            or COMException
                            or InvalidOperationException
                            or ArgumentException
                            or DllNotFoundException
                            or EntryPointNotFoundException
                )
            {
                if (!stop.IsCancellationRequested)
                    Fail($"Windows {CodecName} 视频失败 (0x{ex.HResult:X8})：{ex.Message}");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal void SetCrop(uint width, uint height, RawRect rect) =>
        crop = new VideoCrop(width, height, rect);

    private void Fail(string message)
    {
        if (Interlocked.Exchange(ref error, 1) == 0)
            failed(message);
    }

    private int Receive(ReadOnlySpan<byte> data, uint width, uint height, int negotiatedCodec)
    {
        if (Volatile.Read(ref error) != 0)
            return 0;
        if (
            data.Length is 0 or > 4194304
            || (width == 0) != (height == 0)
            || width > 4096
            || height > 4096
            || negotiatedCodec is not (0 or 1 or 2)
        )
        {
            Fail("收到不支持的视频编码、视频帧或参数头。");
            return 0;
        }
        // The assembler reuses its buffer; the asynchronous decoder owns this copy.
        byte[] bytes = data.ToArray();
        var format = negotiatedCodec switch
        {
            2 => WindowsCodec.Hdr10,
            1 => WindowsCodec.Hevc,
            _ => WindowsCodec.H264,
        };
        if (queue.TryAdd(new Input(bytes, width, height, format)))
            return 1;
        Fail("Windows 视频解码队列已满，请检查显卡驱动或降低串流分辨率。");
        return 0;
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
                // Submit parameter sets with the first access unit of each profile.
                byte[] combined = [.. profile.Data, .. sample.Data];
                first = false;
                yield return combined;
            }
            else
                yield return sample.Data;
        }
    }

    // Called after the producer has joined. DXGI may need the UI thread during Present.
    internal async Task StopAsync()
    {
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
}
