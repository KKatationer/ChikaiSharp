using ChikaiSharp.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ChikaiSharp.Services;

internal sealed class StreamVideoView(Canvas viewport)
{
    internal enum PictureMode
    {
        Fit,
        Stretch,
        Zoom
    }

    private VideoSurface? surface;
    private StreamingSession? session;
    private PictureMode mode;
    private double zoom;

    internal bool HasSurface => surface != null;

    internal (uint Width, uint Height) Resolution { get; private set; }

    internal void Start(StreamingSession current, int fps, bool sync, Action attached, Action presented, Action<string> failed)
    {
        session = current;
        var target = new VideoSurface
        {
            Width = Math.Max(1, viewport.ActualWidth),
            Height = Math.Max(1, viewport.ActualHeight),
            Focusable = false,
        };
        surface = target;
        viewport.Children.Add(target);
        viewport.UpdateLayout();
        attached();

        // Frames queued before a reconnect must not update the replacement surface.
        void Post(Action action) => viewport.Dispatcher.BeginInvoke(() =>
        {
            if (target == surface && current.Video != null)
                action();
        });

        current.StartVideo(target.Handle, (uint)fps, sync,
            (width, height) => Post(() =>
            {
                Resolution = (width, height);
                LayoutPicture();
            }),
            () => Post(presented),
            message => Post(() => failed(message)));
    }

    internal async Task RemoveAsync(Task stopping)
    {
        var target = surface;
        surface = null;
        session = null;
        Resolution = default;
        if (target != null)
            target.Visibility = Visibility.Collapsed;
        try
        {
            // The native renderer still owns the HWND until shutdown completes.
            await stopping;
        }
        finally
        {
            if (target != null)
            {
                viewport.Children.Remove(target);
                target.Dispose();
            }
        }
    }

    internal void SetDisplay(PictureMode pictureMode, double zoomFactor)
    {
        mode = pictureMode;
        zoom = zoomFactor;
        LayoutPicture();
    }

    internal void LayoutPicture()
    {
        if (surface == null || session?.Video is not { } video)
            return;
        double pixelsX = Resolution.Width, pixelsY = Resolution.Height;
        double width = viewport.ActualWidth, height = viewport.ActualHeight;
        if (pixelsX <= 0 || pixelsY <= 0 || width <= 0 || height <= 0)
            return;

        double pictureWidth = width, pictureHeight = height;
        if (mode != PictureMode.Stretch)
        {
            var dpi = VisualTreeHelper.GetDpi(viewport);
            double sourceWidth = pixelsX / dpi.DpiScaleX;
            double sourceHeight = pixelsY / dpi.DpiScaleY;
            double scale = mode == PictureMode.Fit ? Math.Min(width / sourceWidth, height / sourceHeight)
                : zoom == -1 ? Math.Max(width / sourceWidth, height / sourceHeight)
                : Math.Pow(2, zoom);
            pictureWidth = sourceWidth * scale;
            pictureHeight = sourceHeight * scale;
            // Rounding the window size can leave a subpixel gap on either axis.
            if (mode == PictureMode.Fit
                && Math.Abs(pictureWidth - width) * dpi.DpiScaleX < 1
                && Math.Abs(pictureHeight - height) * dpi.DpiScaleY < 1)
            {
                pictureWidth = width;
                pictureHeight = height;
            }
        }

        // A child HWND cannot be clipped by the WPF canvas; crop in video coordinates.
        int x = (int)(pixelsX * Math.Max(0, 1 - width / pictureWidth) / 2) & ~1;
        int y = (int)(pixelsY * Math.Max(0, 1 - height / pictureHeight) / 2) & ~1;
        video.SetCrop(Resolution.Width, Resolution.Height,
            new Vortice.RawRect(x, y, (int)pixelsX - x, (int)pixelsY - y));
        surface.Width = Math.Min(width, pictureWidth);
        surface.Height = Math.Min(height, pictureHeight);
        Canvas.SetLeft(surface, (width - surface.Width) / 2);
        Canvas.SetTop(surface, (height - surface.Height) / 2);
    }
}