using System.Windows;
using System.Windows.Input;
using ChikaiSharp.Models;

namespace ChikaiSharp.Views;

public partial class StreamWindow
{
    private readonly int?[] contacts = new int?[2];
    private readonly bool[] contactClicks = new bool[2];
    private bool mouseClick;
    private long lastTap = -1000;
    private bool TouchpadPressed => mouseClick || contactClicks.Contains(true);

    private void FocusMenuOrScreen(bool show)
    {
        if (show)
            ModeBox.Focus();
        else if (Restricted.IsVisible)
            RestrictedHome.Focus();
        else
            Screen.Focus();
    }

    private void PollPad()
    {
        if (ended || handle == 0)
            return;
        if (WindowStyle == WindowStyle.None && Environment.TickCount64 >= nextControlsCheck)
        {
            nextControlsCheck = Environment.TickCount64 + 120;
            UpdateControls();
        }
        int focus =
            !IsEnabled || Restricted.IsVisible || OwnedWindows.Count != 0 || viewModel.MenuOverride == true ? 0
            : IsActive ? 1
            : padSettings.Background ? 3
            : 0;
        uint actions = wpf_input(handle, TouchpadPressed ? 1 : 0, focus);
        if ((actions & (1u << 16)) != 0 && audioReady)
            SetMicrophone(!viewModel.MicrophoneOn);
    }

    private void ConfigurePointer(Profile profile)
    {
        bool mouse = !profile
            .Setting("mouse_touch_enabled", "true")
            .Equals("false", StringComparison.OrdinalIgnoreCase);
        void Send(int slot, bool down, Point point)
        {
            if (handle == 0 || ended || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0)
                return;
            wpf_pointer(
                handle,
                slot,
                down ? 1 : 0,
                (float)(point.X / Viewport.ActualWidth),
                (float)(point.Y / Viewport.ActualHeight)
            );
            PollPad();
        }
        Viewport.TouchDown += (_, e) =>
        {
            int slot = Array.IndexOf(contacts, null);
            if (slot < 0)
                return;
            Point p = e.GetTouchPoint(Viewport).Position;
            long now = Environment.TickCount64;
            double x = p.X / Viewport.ActualWidth,
                y = p.Y / Viewport.ActualHeight;
            bool first = contacts.All(id => id == null);
            contactClicks[slot] =
                x <= 0.05 || x >= 0.95 || y <= 0.05 || y >= 0.95 || (first && now - lastTap < 500);
            if (first)
                lastTap = now;
            contacts[slot] = e.TouchDevice.Id;
            e.TouchDevice.Capture(Viewport);
            Send(slot, true, p);
            e.Handled = true;
        };
        Viewport.TouchMove += (_, e) =>
        {
            int slot = Array.IndexOf(contacts, e.TouchDevice.Id);
            if (slot >= 0)
                Send(slot, true, e.GetTouchPoint(Viewport).Position);
            e.Handled = true;
        };
        void ReleaseTouch(TouchEventArgs e)
        {
            int slot = Array.IndexOf(contacts, e.TouchDevice.Id);
            if (slot < 0)
                return;
            contacts[slot] = null;
            contactClicks[slot] = false;
            Send(slot, false, default);
        }
        Viewport.TouchUp += (_, e) =>
        {
            ReleaseTouch(e);
            e.TouchDevice.Capture(null);
            e.Handled = true;
        };
        Viewport.LostTouchCapture += (_, e) => ReleaseTouch(e);
        Viewport.MouseDown += (_, e) =>
        {
            if (!mouse || e.StylusDevice != null)
                return;
            Screen.Focus();
            Viewport.CaptureMouse();
            mouseClick = e.ChangedButton != MouseButton.Left;
            if (mouseClick)
                PollPad();
        };
        Viewport.MouseMove += (_, e) =>
        {
            if (
                mouse
                && e.StylusDevice == null
                && Viewport.IsMouseCaptured
                && e.LeftButton == MouseButtonState.Pressed
            )
                Send(0, true, e.GetPosition(Viewport));
        };
        Viewport.MouseUp += (_, e) =>
        {
            if (Viewport.IsMouseCaptured)
                Viewport.ReleaseMouseCapture();
        };
        Viewport.LostMouseCapture += (_, _) =>
        {
            mouseClick = false;
            Send(0, false, default);
        };
        Deactivated += (_, _) =>
        {
            Array.Clear(contacts);
            Array.Clear(contactClicks);
            mouseClick = false;
        };
    }
}
