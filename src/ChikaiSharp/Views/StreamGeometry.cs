using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using ChikaiSharp.Models;

namespace ChikaiSharp.Views;

internal static class StreamGeometry
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X,
            Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds
    {
        public int Left,
            Top,
            Right,
            Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Monitor,
            Work;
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
    private static extern bool AdjustWindowRectExForDpi(
        ref Bounds bounds,
        int style,
        bool menu,
        int exStyle,
        uint dpi
    );

    [DllImport("user32")]
    private static extern bool SetWindowPos(
        nint hwnd,
        nint after,
        int x,
        int y,
        int width,
        int height,
        uint flags
    );

    private static bool Monitor(nint monitor, out MonitorInfo info, out uint dpi)
    {
        info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        dpi = 96;
        return GetMonitorInfo(monitor, ref info)
            && GetDpiForMonitor(monitor, 0, out dpi, out _) == 0
            && dpi > 0;
    }

    internal static Action Attach(Window window, Func<Profile> profile, string key)
    {
        nint hwnd = 0;
        string? last = null;
        void RestoreCurrent()
        {
            if (hwnd != 0 && window.WindowState == WindowState.Normal)
                Restore(hwnd, window, profile().Setting(key, ""));
        }
        if (profile().Setting(key, "").StartsWith("@Rect(", StringComparison.Ordinal))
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
            last = FormattableString.Invariant(
                $"@Rect({x} {y} {Logical(client.Right)} {Logical(client.Bottom)})"
            );
        }
        window.SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(window).Handle;
            RestoreCurrent();
            HwndSource
                .FromHwnd(hwnd)
                ?.AddHook(
                    (nint h, int msg, nint w, nint l, ref bool handled) =>
                    {
                        if (msg == 0x0232 || msg == 0x0112)
                            Capture(); // end of a move/resize, or before a system command
                        return 0;
                    }
                );
        };
        window.ContentRendered += (_, _) => Capture();
        window.Closing += (_, _) => Capture();
        window.Closed += (_, _) =>
        {
            if (last != null)
            {
                try
                {
                    profile().Set(key, last);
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
        return RestoreCurrent;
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
        Point origin = new() { X = Number(1), Y = Number(2) };
        if (!Monitor(MonitorFromPoint(origin, 2), out var info, out uint dpi))
            return;
        int Pixels(double n) => (int)Math.Round(n * dpi / 96.0);
        Bounds border = default;
        if (
            !AdjustWindowRectExForDpi(
                ref border,
                GetWindowLong(hwnd, -16),
                false,
                GetWindowLong(hwnd, -20),
                dpi
            )
        )
            return;
        var work = info.Work;
        width = Math.Min(
            work.Right - work.Left,
            Math.Max(Pixels(window.MinWidth), Pixels(width) + border.Right - border.Left)
        );
        height = Math.Min(
            work.Bottom - work.Top,
            Math.Max(Pixels(window.MinHeight), Pixels(height) + border.Bottom - border.Top)
        );
        int x = info.Monitor.Left + Pixels(origin.X - info.Monitor.Left) + border.Left;
        int y = info.Monitor.Top + Pixels(origin.Y - info.Monitor.Top) + border.Top;
        SetWindowPos(
            hwnd,
            0,
            Math.Clamp(x, work.Left, work.Right - width),
            Math.Clamp(y, work.Top, work.Bottom - height),
            width,
            height,
            0x14
        );
    }
}
