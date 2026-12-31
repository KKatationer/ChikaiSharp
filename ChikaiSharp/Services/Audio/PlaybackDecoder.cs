using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class PlaybackDecoder
{
    private readonly int channels;
    private readonly byte[] state;

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int opus_decoder_get_size(int channels);

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int opus_decoder_init(byte* state, int rate, int channels);

    [DefaultDllImportSearchPaths(NativeOpus.Search)]
    [DllImport(NativeOpus.Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int opus_decode(byte* state, byte* data, int length, short* pcm, int frames, int fec);

    internal unsafe PlaybackDecoder(int rate, int channels)
    {
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels));

        this.channels = channels;
        int size = opus_decoder_get_size(channels);
        NativeOpus.CheckExport(nameof(opus_decode));
        if (size <= 0)
            throw new InvalidOperationException("无法获取 Opus 解码器大小。");

        state = GC.AllocateArray<byte>(size, pinned: true);
        fixed (byte* ptr = state)
        {
            int result = opus_decoder_init(ptr, rate, channels);
            if (result != 0)
                throw new InvalidOperationException($"Opus 解码初始化失败：{result}");
        }
    }

    internal unsafe int Decode(ReadOnlySpan<byte> packet, Span<short> pcm, int frames)
    {
        if (frames <= 0 || frames > pcm.Length / channels)
            throw new ArgumentOutOfRangeException(nameof(frames));

        fixed (byte* decoder = state)
        fixed (byte* input = packet)
        fixed (short* output = pcm)
        {
            int result = opus_decode(decoder, input, packet.Length, output, frames, 0);
            if (result < 0)
                throw new InvalidOperationException($"Opus 解码失败：{result}");
            return result;
        }
    }
}