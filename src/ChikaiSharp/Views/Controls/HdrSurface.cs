using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ChikaiSharp.Services;
using ChikaiSharp.Models;

namespace ChikaiSharp.Views.Controls;

internal sealed class HdrSurface(bool hdr, Profile profile) : HwndHost
{
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int exStyle,
        string cls,
        string title,
        int style,
        int x,
        int y,
        int w,
        int h,
        nint parent,
        nint menu,
        nint instance,
        nint param
    );

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport(Native.Library)]
    private static extern nint wpf_hdr_new(nint hwnd, int hdr, int shareDevice);

    [DllImport(Native.Library)]
    private static extern nint wpf_decode_device(nint renderer);

    [DllImport(Native.Library)]
    private static extern void wpf_render_counts(nint renderer, out ulong direct, out ulong upload);

    internal nint DecodeDevice => wpf_decode_device(renderer);
    internal (ulong Direct, ulong Upload) Counts
    {
        get
        {
            wpf_render_counts(renderer, out var direct, out var upload);
            return (direct, upload);
        }
    }

    [DllImport(Native.Library)]
    private static extern void wpf_render_preset(
        nint renderer,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string preset
    );

    [DllImport(Native.Library)]
    internal static extern int wpf_render_option(
        nint renderer,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value
    );

    [DllImport(Native.Library)]
    private static extern void wpf_render_shader(nint renderer, int index, byte[] source, int size);

    [DllImport(Native.Library)]
    private static extern void wpf_hdr_free(nint renderer);

    [DllImport(Native.Library)]
    private static extern int wpf_hdr_present(nint renderer, nint player, int mode, double zoom);

    [DllImport(Native.Library)]
    private static extern void wpf_display_target(
        nint renderer,
        int primaries,
        int transfer,
        int peak,
        int contrast
    );

    [DllImport(Native.Library)]
    private static extern int wpf_device_lost(nint renderer);

    [DllImport(Native.Library)]
    private static extern int wpf_rebuild_swapchain(nint renderer);

    [DllImport(Native.Library)]
    private static extern void wpf_queue_setup(
        nint renderer,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mixer
    );

    [DllImport(Native.Library)]
    private static extern int wpf_queue_push(nint renderer, nint player);

    [DllImport(Native.Library)]
    private static extern int wpf_queue_present(
        nint renderer,
        int mode,
        double zoom,
        double interval
    );

    [DllImport(Native.Library)]
    private static extern void wpf_queue_reset(nint renderer);

    [DllImport(Native.Library)]
    private static extern double wpf_queue_depth_average(nint renderer);

    internal double QueueDepthAverage => wpf_queue_depth_average(renderer);
    internal bool Queued { get; } = !SessionOptions.Flag(profile, "direct_frame_mapping", true);
    internal bool Sync { get; } = SessionOptions.Flag(profile, "vsync", false);
    internal bool DeviceLost => Ready && wpf_device_lost(renderer) != 0;

    internal bool RebuildSwapchain() => Ready && wpf_rebuild_swapchain(renderer) != 0;

    internal int Push(nint player) => wpf_queue_push(renderer, player);

    internal int PresentQueue(int mode, double zoom, double interval) =>
        wpf_queue_present(renderer, mode, zoom, interval);

    internal void ResetQueue()
    {
        if (Ready && Queued)
            wpf_queue_reset(renderer);
    }

    private nint renderer;

    internal void ApplySettings()
    {
        if (renderer == 0)
            return;
        wpf_display_target(
            renderer,
            profile.Number("display_target_prim", 0, 0, 17),
            profile.Number("display_target_trc", 0, 0, 16),
            profile.Number("display_target_peak", 0, 0, 10000),
            profile.Number("display_target_contrast", 0, -1, 1000000)
        );
        string preset = profile.Setting("placebo_preset", "high_quality");
        wpf_render_preset(renderer, preset);
        if (preset == "custom")
            foreach (
                var entry in profile
                    .RenderOptions()
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            )
                wpf_render_option(renderer, entry.Key, entry.Value);
        if (preset is "high_quality_spatial" or "high_quality_advanced_spatial" or "custom")
        {
            string[] shaders = ["FSR", "FSRCNNX_x2_8-0-4-1", "FSRCNNX_x2_16-0-4-1"];
            for (int i = 0; i < shaders.Length; i++)
            {
                var uri = new Uri(
                    "/ChikaiSharp;component/Assets/Shaders/" + shaders[i] + ".glsl",
                    UriKind.Relative
                );
                using var stream = Application.GetResourceStream(uri).Stream;
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                wpf_render_shader(renderer, i, bytes.ToArray(), (int)bytes.Length);
            }
        }
    }

    internal bool Ready => renderer != 0;

    internal int Present(nint player, int mode, double zoom) =>
        wpf_hdr_present(renderer, player, mode, zoom);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        const int childVisibleDisabled = 0x40000000 | 0x10000000 | 0x08000000;
        var window = CreateWindowEx(
            0,
            "STATIC",
            "",
            childVisibleDisabled,
            0,
            0,
            1,
            1,
            parent.Handle,
            0,
            0,
            0
        );
        if (window == 0)
            throw new System.ComponentModel.Win32Exception();
        renderer = wpf_hdr_new(
            window,
            hdr ? 1 : 0,
            SessionOptions.Flag(profile, "use_zero_copy", true)
            && profile.Setting("hw_decoder", "auto") is "auto" or "d3d11va"
                ? 1
                : 0
        );
        if (Ready && Queued)
            wpf_queue_setup(renderer, profile.Setting("placebo_frame_mixer", "none"));
        ApplySettings();
        return new HandleRef(this, window);
    }

    protected override void DestroyWindowCore(HandleRef window)
    {
        if (renderer != 0)
            wpf_hdr_free(renderer);
        renderer = 0;
        DestroyWindow(window.Handle);
    }
}
