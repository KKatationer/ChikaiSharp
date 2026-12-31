using ChikaiSharp.Models;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;
using MfResult = Vortice.MediaFoundation.ResultCode;

namespace ChikaiSharp.Services;

internal static class WindowsVideo
{
    private static readonly Guid H264Decoder = new Guid("62ce7e72-4c71-4d20-b15d-452831a87d9d");

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    internal static (uint Submitted, uint Presented, uint BeforeDrain) Play(nint window, uint width, uint height, uint fps, IEnumerable<ReadOnlyMemory<byte>> samples, CancellationToken cancel, Action? presented = null, Func<RawRect>? crop = null, bool sync = true, WindowsCodec codec = WindowsCodec.H264, VideoBuffer? live = null)
    {
        if (window == 0 || width == 0 || height == 0 || fps == 0)
            throw new ArgumentException("无效的视频输出窗口、分辨率或帧率。");

        MFStartup(false).CheckError();
        try
        {
            return PlayCore(window, width, height, fps, samples, cancel, presented, crop, sync, codec, live);
        }
        finally
        {
            MFShutdown().CheckError();
        }
    }

    private static (uint Submitted, uint Presented, uint BeforeDrain) PlayCore(nint window, uint width, uint height, uint fps, IEnumerable<ReadOnlyMemory<byte>> samples, CancellationToken cancel, Action? presented, Func<RawRect>? crop, bool sync, WindowsCodec codec, VideoBuffer? live)
    {
        bool main10 = codec is WindowsCodec.HevcMain10 or WindowsCodec.Hdr10;
        var inputFormat = codec == WindowsCodec.H264 ? VideoFormatGuids.H264 : VideoFormatGuids.Hevc;
        var outputFormat = main10 ? VideoFormatGuids.P010 : VideoFormatGuids.NV12;
        var textureFormat = main10 ? Format.P010 : Format.NV12;
        using var device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.VideoSupport | DeviceCreationFlags.BgraSupport, FeatureLevel.Level_11_0);
        using var immediate = device.ImmediateContext;
        using var threads = immediate.QueryInterface<ID3D11Multithread>();
        threads.SetMultithreadProtected(true);
        using var video = device.QueryInterface<ID3D11VideoDevice>();
        using var context = immediate.QueryInterface<ID3D11VideoContext>();
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        using var chain = factory.CreateSwapChainForHwnd(device, window, new SwapChainDescription1 { Width = width, Height = height, Format = main10 ? Format.R10G10B10A2_UNorm : Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput, BufferCount = 2, SwapEffect = SwapEffect.FlipDiscard, });
        using var formats = video.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription { InputWidth = width, InputHeight = height, OutputWidth = width, OutputHeight = height, InputFrameRate = new Rational(fps, 1), OutputFrameRate = new Rational(fps, 1), InputFrameFormat = VideoFrameFormat.Progressive, });
        using var processor = video.CreateVideoProcessor(formats, 0);
        using var target = chain.GetBuffer<ID3D11Texture2D>(0);
        using var output = video.CreateVideoProcessorOutputView(target, formats, new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D, });
        var fullFrame = new RawRect(0, 0, (int)width, (int)height);
        using var hdrContext = codec == WindowsCodec.Hdr10 ? context.QueryInterface<ID3D11VideoContext1>() : null;
        using var hdrChain = codec == WindowsCodec.Hdr10 ? chain.QueryInterface<IDXGISwapChain3>() : null;
        using var hdrFormats = codec == WindowsCodec.Hdr10 ? formats.QueryInterface<ID3D11VideoProcessorEnumerator1>() : null;
        ColorSpaceType? lastOutput = null;

        if (hdrContext == null)
            context.VideoProcessorSetStreamColorSpace(processor, 0, new VideoProcessorColorSpace { YCbCr_Matrix = 1 });
        else
            ConfigureHdr();

        void ConfigureHdr()
        {
            const ColorSpaceType source = ColorSpaceType.YcbcrStudioG2084LeftP2020;
            const ColorSpaceType pq = ColorSpaceType.RgbFullG2084NoneP2020;
            using var current = chain.GetContainingOutput();
            using var display = current.QueryInterface<IDXGIOutput6>();
            var destination = display.Description1.ColorSpace == pq ? pq : ColorSpaceType.RgbFullG22NoneP709;
            if (destination == lastOutput)
                return;

            if ((hdrChain!.CheckColorSpaceSupport(destination) &
                SwapChainColorSpaceSupportFlags.Present) == 0 ||
                !hdrFormats!.CheckVideoProcessorFormatConversion(Format.P010, source, Format.R10G10B10A2_UNorm, destination))
                throw new NotSupportedException("显卡或显示器不支持所需的 HDR 色彩转换，请选择 HEVC SDR。");

            hdrContext!.VideoProcessorSetStreamColorSpace1(processor, 0, source);
            hdrContext.VideoProcessorSetOutputColorSpace1(processor, destination);
            hdrChain.SetColorSpace1(destination);
            lastOutput = destination;
        }

        using var manager = MFCreateDXGIDeviceManager();
        manager.ResetDevice(device).CheckError();
        using var decoder = CreateDecoder(codec);
        using var attributes = decoder.Attributes;
        attributes.Set(SinkWriterAttributeKeys.LowLatency, 1u).CheckError();
        decoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
        using var type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, inputFormat).CheckError();
        if (main10)
            type.Set(MediaTypeAttributeKeys.Mpeg2Profile, 2u).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)width << 32) | height).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)fps << 32) | 1UL).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u).CheckError(); // MFVideoInterlace_Progressive
        decoder.SetInputType(0, type, 0);
        SelectOutput(decoder, outputFormat);
        decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        uint submitted = 0;
        uint withoutOutput = 0;
        uint shown = 0;
        var streams = new VideoProcessorStream[1];

        void Receive()
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                OutputDataBuffer decoded = default;
                long outputStart = Environment.TickCount64;
                var hr = decoder.ProcessOutput(0, 1, ref decoded, out _);
                LogDelay("解码输出", outputStart);
                using var sample = decoded.Sample;
                using var events = decoded.Events;
                if (hr == MfResult.TransformNeedMoreInput)
                    return;

                if (hr == MfResult.TransformStreamChange)
                {
                    SelectOutput(decoder, outputFormat);
                    continue;
                }

                hr.CheckError();
                if (sample == null)
                    throw new InvalidOperationException("Decoder returned no sample");
                withoutOutput = 0;
                if (live?.SkipDisplay(Environment.TickCount64) == true)
                    continue;

                using var buffer = sample.GetBufferByIndex(0);
                using var surface = buffer.QueryInterface<IMFDXGIBuffer>();
                using var texture = new ID3D11Texture2D(surface.GetResource(typeof(ID3D11Texture2D).GUID));
                using var owner = texture.Device;
                var info = texture.Description;
                if (owner.NativePointer != device.NativePointer ||
                    info.Format != textureFormat ||
                    info.Width < width ||
                    info.Height < height ||
                    (info.BindFlags & BindFlags.Decoder) == 0)
                    throw new InvalidOperationException($"显卡未返回同设备的 {textureFormat} 解码纹理。");

                uint slice = surface.SubresourceIndex;
                using var input = video.CreateVideoProcessorInputView(texture, formats, new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D, Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = slice / info.MipLevels, MipSlice = slice % info.MipLevels, }, });
                streams[0] = new VideoProcessorStream { Enable = true, InputSurface = input };
                if (hdrChain != null && shown != 0 && shown % fps == 0)
                    ConfigureHdr();

                context.VideoProcessorSetStreamSourceRect(processor, 0, true, crop?.Invoke() ?? fullFrame);
                long displayStart = Environment.TickCount64;
                context.VideoProcessorBlt(processor, output, shown, streams).CheckError();
                var present = chain.Present(sync ? 1u : 0u, PresentFlags.None);
                LogDelay("显示提交", displayStart);
                present.CheckError();

                if (presented != null && present.Code == 0x087A0001)
                {
                    live?.Displayed(Environment.TickCount64);
                    continue; // DXGI_STATUS_OCCLUDED
                }

                if (present.Code != 0)
                    throw new InvalidOperationException($"Present status: {present}");

                shown++;
                live?.Displayed(Environment.TickCount64);
                presented?.Invoke();
            }
        }

        foreach (var data in samples)
        {
            cancel.ThrowIfCancellationRequested();
            if (data.IsEmpty)
                throw new InvalidOperationException("视频样本为空。");

            if (live?.Flush == true)
            {
                decoder.ProcessMessage(TMessageType.MessageCommandFlush, 0);
                decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
                withoutOutput = 0;
            }

            using var buffer = MFCreateMemoryBuffer(data.Length);
            buffer.Lock(out var dest, out _, out _);
            try
            {
                unsafe
                {
                    data.Span.CopyTo(new Span<byte>((void*)dest, data.Length));
                }
            }
            finally
            {
                buffer.Unlock();
            }

            buffer.CurrentLength = data.Length;
            using var sample = MFCreateSample();
            sample.AddBuffer(buffer);
            sample.SampleTime = submitted * TimeSpan.TicksPerSecond / fps;
            sample.SampleDuration =
                (submitted + 1) * TimeSpan.TicksPerSecond / fps - sample.SampleTime;
            long inputStart = Environment.TickCount64;
            decoder.ProcessInput(0, sample, 0);
            LogDelay("解码输入", inputStart);
            submitted++;
            withoutOutput++;
            Receive();
            if (live != null && withoutOutput >= fps * 2)
                throw new InvalidOperationException("持续收到视频帧，但解码器没有输出。");
        }

        uint beforeDrain = shown;
        decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
        decoder.ProcessMessage(TMessageType.MessageCommandDrain, 0);
        Receive();
        decoder.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
        return (submitted, shown, beforeDrain);
    }

    private static void LogDelay(string stage, long start)
    {
        long elapsed = Environment.TickCount64 - start;
        if (elapsed >= 100)
            System.Diagnostics.Trace.WriteLine($"视频{stage}耗时 {elapsed} ms。");
    }

    private static IMFTransform CreateDecoder(WindowsCodec codec)
    {
        if (codec == WindowsCodec.H264)
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(H264Decoder, 0, 1, typeof(IMFTransform).GUID, out var pointer));
            return new IMFTransform(pointer);
        }

        var input = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.Hevc,
        };
        using var candidates = MFTEnumEx(TransformCategoryGuids.VideoDecoder, (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter), input, null);
        var activation = candidates.FirstOrDefault()
            ?? throw new NotSupportedException("Windows 未找到 HEVC 解码器，请安装 HEVC 视频扩展，或在串流设置中选择 H.264。");

        var decoder = activation.ActivateObject<IMFTransform>();
        var detached = activation.DetachObject();
        if (detached.Failure)
        {
            decoder.Dispose();
            detached.CheckError();
        }
        return decoder;
    }

    private static void SelectOutput(IMFTransform decoder, Guid format)
    {
        for (int i = 0; ; i++)
        {
            using var type = decoder.GetOutputAvailableType(0, i);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != format)
                continue;

            decoder.SetOutputType(0, type, 0);
            return;
        }
    }
}