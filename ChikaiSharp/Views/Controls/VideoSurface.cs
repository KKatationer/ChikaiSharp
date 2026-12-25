using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ChikaiSharp.Views.Controls;

internal sealed class VideoSurface : HwndHost
{
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string cls, string title, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint hwnd);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        const int childVisibleDisabled = 0x40000000 | 0x10000000 | 0x08000000;
        nint window = CreateWindowEx(0, "STATIC", "", childVisibleDisabled, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (window == 0)
            throw new System.ComponentModel.Win32Exception();
        return new HandleRef(this, window);
    }

    protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);
}
