using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace ChikaiSharp.Services;

internal sealed class StreamInput
{
    private readonly FrameworkElement viewport;
    private readonly Func<int> getFocus;
    private readonly Action toggleMicrophone;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly int?[] contacts = new int?[2];
    private readonly bool[] contactClicks = new bool[2];
    private bool mouseClick;
    private long lastTap = -1000;
    private StreamingSession? session;

    internal StreamInput(FrameworkElement viewport, bool mouseEnabled, Func<int> getFocus, Action focusScreen, Action toggleMicrophone)
    {
        this.viewport = viewport;
        this.getFocus = getFocus;
        this.toggleMicrophone = toggleMicrophone;
        timer.Tick += (_, _) => Poll();
        ConfigureTouchInput();
        ConfigureMouseInput(mouseEnabled, focusScreen);
    }

    internal void Start(StreamingSession current)
    {
        session = current;
        timer.Start();
    }

    internal void Stop()
    {
        timer.Stop();
        session = null;
        ClearContacts();
        lastTap = -1000;
    }

    internal void Deactivate()
    {
        ClearContacts();
        Submit(0);
    }

    private void ClearContacts()
    {
        Array.Clear(contacts);
        Array.Clear(contactClicks);
        mouseClick = false;
    }

    private void Poll()
    {
        if (session?.Network != null)
            Submit(getFocus());
    }

    private void Submit(int focus)
    {
        if (session is not { Pad: { } pad, Network: { } network })
            return;
        bool pressed = mouseClick || contactClicks.Contains(true);
        var state = pad.Poll(pressed, focus, out bool toggleMic);
        network.Submit(state);
        if (toggleMic)
            toggleMicrophone();
    }

    private void SendPointer(int slot, bool down, Point point)
    {
        if (session?.Network == null || viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0)
            return;
        session.Pad?.Pointer(slot, down,
            (float)(point.X / viewport.ActualWidth),
            (float)(point.Y / viewport.ActualHeight));
        Poll();
    }

    private void ConfigureTouchInput()
    {
        viewport.TouchDown += (_, e) =>
        {
            int slot = Array.IndexOf(contacts, null);
            if (slot < 0)
                return;
            Point point = e.GetTouchPoint(viewport).Position;
            long now = Environment.TickCount64;
            double x = point.X / viewport.ActualWidth;
            double y = point.Y / viewport.ActualHeight;
            bool first = contacts.All(id => id == null);
            contactClicks[slot] = x <= 0.05 || x >= 0.95 || y <= 0.05 || y >= 0.95 || (first && now - lastTap < 500);
            if (first)
                lastTap = now;
            contacts[slot] = e.TouchDevice.Id;
            e.TouchDevice.Capture(viewport);
            SendPointer(slot, true, point);
            e.Handled = true;
        };
        viewport.TouchMove += (_, e) =>
        {
            int slot = Array.IndexOf(contacts, e.TouchDevice.Id);
            if (slot >= 0)
                SendPointer(slot, true, e.GetTouchPoint(viewport).Position);
            e.Handled = true;
        };
        viewport.TouchUp += (_, e) =>
        {
            ReleaseTouch(e);
            e.TouchDevice.Capture(null);
            e.Handled = true;
        };
        viewport.LostTouchCapture += (_, e) => ReleaseTouch(e);
    }

    private void ReleaseTouch(TouchEventArgs e)
    {
        int slot = Array.IndexOf(contacts, e.TouchDevice.Id);
        if (slot < 0)
            return;
        contacts[slot] = null;
        contactClicks[slot] = false;
        SendPointer(slot, false, default);
    }

    private void ConfigureMouseInput(bool enabled, Action focusScreen)
    {
        viewport.MouseDown += (_, e) =>
        {
            if (!enabled || e.StylusDevice != null)
                return;
            focusScreen();
            viewport.CaptureMouse();
            mouseClick = e.ChangedButton != MouseButton.Left;
            if (mouseClick)
                Poll();
        };
        viewport.MouseMove += (_, e) =>
        {
            if (enabled && e.StylusDevice == null && viewport.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
                SendPointer(0, true, e.GetPosition(viewport));
        };
        viewport.MouseUp += (_, _) =>
        {
            if (viewport.IsMouseCaptured)
                viewport.ReleaseMouseCapture();
        };
        viewport.LostMouseCapture += (_, _) =>
        {
            mouseClick = false;
            SendPointer(0, false, default);
        };
    }
}