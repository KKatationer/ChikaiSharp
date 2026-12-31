using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using ChikaiSharp.Models;

namespace ChikaiSharp.Views;

internal static class WindowPlacement
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Monitor;
        public Bounds Work;
        public int Flags;
    }

    [DllImport("user32")]
    private static extern nint MonitorFromPoint(Point point, int flags);

    [DllImport("user32")]
    private static extern nint MonitorFromWindow(nint hwnd, int flags);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("shcore")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    [DllImport("user32")]
    private static extern bool ClientToScreen(nint hwnd, ref Point point);

    [DllImport("user32")]
    private static extern bool GetClientRect(nint hwnd, out Bounds bounds);

    [DllImport("user32", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32")]
    private static extern bool AdjustWindowRectExForDpi(ref Bounds bounds, int style, bool menu, int exStyle, uint dpi);

    [DllImport("user32")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    private static bool Monitor(nint monitor, out MonitorInfo info, out uint dpi)
    {
        info = new()
        {
            Size = Marshal.SizeOf<MonitorInfo>()
        };
        dpi = 96;
        return GetMonitorInfo(monitor, ref info)
            && GetDpiForMonitor(monitor, 0, out dpi, out _) == 0
            && dpi > 0;
    }

    internal static void SizeForVideo(Window window, FrameworkElement controls)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!Monitor(MonitorFromWindow(hwnd, 2), out var info, out uint dpi))
            throw new InvalidOperationException("无法获取串流窗口所在显示器的尺寸。");

        Bounds frame = default;
        if (!AdjustWindowRectExForDpi(
            ref frame,
            GetWindowLong(hwnd, -16),
            false,
            GetWindowLong(hwnd, -20),
            dpi))
            throw new InvalidOperationException("无法计算串流窗口边框尺寸。");

        double scale = dpi / 96.0;
        int frameWidth = frame.Right - frame.Left;
        int frameHeight = frame.Bottom - frame.Top;
        int availableWidth = info.Work.Right - info.Work.Left - frameWidth;
        int availableHeight = info.Work.Bottom - info.Work.Top - frameHeight;

        // Measure without wrapping first, then reserve the actual toolbar height at the chosen width.
        controls.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int width = Math.Min((int)Math.Round(controls.DesiredSize.Width * scale), availableWidth);
        while (width > 0)
        {
            controls.Measure(new Size(width / scale, double.PositiveInfinity));
            int barHeight = (int)Math.Round(controls.DesiredSize.Height * scale);
            int videoHeight = (int)Math.Round(width * 9.0 / 16);
            if (videoHeight + barHeight <= availableHeight)
            {
                int outerWidth = width + frameWidth;
                int outerHeight = videoHeight + barHeight + frameHeight;
                int x = info.Monitor.Left + (info.Monitor.Right - info.Monitor.Left - outerWidth) / 2;
                int y = info.Monitor.Top + (info.Monitor.Bottom - info.Monitor.Top - outerHeight) / 2;
                if (!SetWindowPos(
                    hwnd,
                    0,
                    Math.Clamp(x, info.Work.Left, info.Work.Right - outerWidth),
                    Math.Clamp(y, info.Work.Top, info.Work.Bottom - outerHeight),
                    outerWidth,
                    outerHeight,
                    0x14))
                    throw new InvalidOperationException("无法设置串流窗口的位置和尺寸。");
                return;
            }
            width = (availableHeight - barHeight) * 16 / 9;
        }
        throw new InvalidOperationException("显示器工作区不足以容纳串流窗口。");
    }

    internal static void TrackPlacement(Window window, Profile profile, string key)
    {
        nint hwnd = 0;
        string? last = null;
        void RestoreCurrent()
        {
            if (hwnd != 0 && window.WindowState == WindowState.Normal)
                Restore(hwnd, window, profile.Setting(key, ""));
        }
        if (profile.Setting(key, "").StartsWith("@Rect(", StringComparison.Ordinal))
            window.WindowStartupLocation = WindowStartupLocation.Manual;
        void Capture()
        {
            if (
                hwnd == 0
                || window.WindowState != WindowState.Normal
                || window.WindowStyle == WindowStyle.None
            )
                return;
            Point origin = default;
            if (
                !ClientToScreen(hwnd, ref origin)
                || !GetClientRect(hwnd, out var client)
                || client.Right <= 0
                || client.Bottom <= 0
                || !Monitor(MonitorFromWindow(hwnd, 2), out var info, out uint dpi)
            )
                return;
            int Logical(int n) => (int)Math.Round(n * 96.0 / dpi);
            int x = info.Monitor.Left + Logical(origin.X - info.Monitor.Left);
            int y = info.Monitor.Top + Logical(origin.Y - info.Monitor.Top);
            last = FormattableString.Invariant($"@Rect({x} {y} {Logical(client.Right)} {Logical(client.Bottom)})");
        }
        window.SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(window).Handle;
            RestoreCurrent();
            HwndSource
                .FromHwnd(hwnd)
                ?.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
                {
                    if (msg == 0x0232 || msg == 0x0112)
                        Capture(); // end of a move/resize, or before a system command
                    return 0;
                });
        };
        window.ContentRendered += (_, _) => Capture();
        window.Closing += (_, _) => Capture();
        window.Closed += (_, _) =>
        {
            if (last != null)
            {
                try
                {
                    profile.Set(key, last);
                }
                catch (Exception ex)
                    when (ex
                            is UnauthorizedAccessException
                                or System.Security.SecurityException
                                or System.IO.IOException
                    )
                {
                    System.Diagnostics.Trace.WriteLine(ex.Message);
                }
            }
        };
    }

    private static void Restore(nint hwnd, Window window, string value)
    {
        var match = Regex.Match(value, @"^@Rect\((-?\d{1,8}) (-?\d{1,8}) (\d{1,6}) (\d{1,6})\)$");
        if (!match.Success)
            return;
        int Number(int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        int width = Number(3),
            height = Number(4);
        if (width < 1 || height < 1)
            return;
        Point origin = new()
        {
            X = Number(1),
            Y = Number(2)
        };
        if (!Monitor(MonitorFromPoint(origin, 2), out var info, out uint dpi))
            return;
        int Pixels(double n) => (int)Math.Round(n * dpi / 96.0);
        Bounds border = default;
        if (
            !AdjustWindowRectExForDpi(ref border, GetWindowLong(hwnd, -16), false, GetWindowLong(hwnd, -20), dpi)
        )
            return;
        var work = info.Work;
        width = Math.Min(work.Right - work.Left, Math.Max(Pixels(window.MinWidth), Pixels(width) + border.Right - border.Left));
        height = Math.Min(work.Bottom - work.Top, Math.Max(Pixels(window.MinHeight), Pixels(height) + border.Bottom - border.Top));
        int x = info.Monitor.Left + Pixels(origin.X - info.Monitor.Left) + border.Left;
        int y = info.Monitor.Top + Pixels(origin.Y - info.Monitor.Top) + border.Top;
        SetWindowPos(hwnd, 0, Math.Clamp(x, work.Left, work.Right - width), Math.Clamp(y, work.Top, work.Bottom - height), width, height, 0x14);
    }
}