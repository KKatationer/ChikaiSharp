using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ChikaiSharp.Views.Controls;

internal sealed class VideoSurface : HwndHost
{
    private const string ClassName = "ChikaiSharp.VideoSurface";
    private static readonly nint Instance = GetModuleHandle(null);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public nint WindowProc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background, MenuName;
        public string Name;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);

    [DllImport("gdi32")]
    private static extern nint GetStockObject(int index);

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass windowClass);

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string cls, string title, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint hwnd);

    static VideoSurface()
    {
        // SS_BLACKRECT uses a theme color, not necessarily the viewport's pure black.
        const int blackBrush = 4;
        var windowClass = new WindowClass
        {
            Name = ClassName,
            Instance = Instance,
            WindowProc = NativeLibrary.GetExport(GetModuleHandle("user32.dll"), "DefWindowProcW"),
            Background = GetStockObject(blackBrush),
        };
        if (RegisterClass(ref windowClass) == 0)
            throw new System.ComponentModel.Win32Exception();
    }

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        const int childVisibleDisabled = 0x40000000 | 0x10000000 | 0x08000000;
        nint window = CreateWindowEx(0, ClassName, "", childVisibleDisabled, 0, 0, 1, 1, parent.Handle, 0, Instance, 0);
        if (window == 0)
            throw new Win32Exception();
        return new HandleRef(this, window);
    }

    protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);
}