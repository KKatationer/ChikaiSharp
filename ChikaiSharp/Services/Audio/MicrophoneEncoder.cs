using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class MicrophoneEncoder
{
    private const int ApplicationRestrictedLowDelay = 2051;
    private const int SignalMusic = 3002;
    private const int SetBitrate = 4002;
    private const int SetVbr = 4006;
    private const int SetSignal = 4024;

    private readonly byte[] state;

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int opus_encoder_get_size(int channels);

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int opus_encoder_init(byte* state, int rate, int channels, int application);

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int opus_encoder_ctl(byte* state, int request, int value);

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int opus_encode(byte* state, short* pcm, int frames, byte* data, int capacity);

    internal unsafe MicrophoneEncoder()
    {
        int size = opus_encoder_get_size(2);
        NativeOpus.CheckExport(nameof(opus_encode));

        if (size <= 0)
            throw new InvalidOperationException("无法获取 Opus 编码器大小。");

        state = GC.AllocateArray<byte>(size, pinned: true);
        fixed (byte* ptr = state)
        {
            Check(opus_encoder_init(ptr, WindowsAudio.Rate, 2, ApplicationRestrictedLowDelay));
            Check(opus_encoder_ctl(ptr, SetBitrate, 32000));
            Check(opus_encoder_ctl(ptr, SetVbr, 0));
            Check(opus_encoder_ctl(ptr, SetSignal, SignalMusic));
        }
    }

    private static void Check(int result)
    {
        if (result != 0)
            throw new InvalidOperationException($"Opus 编码初始化失败：{result}");
    }

    internal unsafe int Encode(ReadOnlySpan<short> pcm, Span<byte> packet)
    {
        if (pcm.Length != WindowsAudio.Frame * 2)
            throw new ArgumentException("麦克风采样帧长度无效。", nameof(pcm));

        if (packet.Length < WindowsAudio.PacketSize)
            throw new ArgumentException("麦克风输出缓冲区不足。", nameof(packet));

        fixed (byte* encoder = state)
        fixed (short* input = pcm)
        fixed (byte* output = packet)
        {
            return opus_encode(encoder, input, WindowsAudio.Frame, output, WindowsAudio.PacketSize);
        }
    }
}