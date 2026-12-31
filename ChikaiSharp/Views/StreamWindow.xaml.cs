using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;
using PictureMode = ChikaiSharp.Services.StreamVideoView.PictureMode;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ChikaiSharp.Views;

public partial class StreamWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    private readonly StreamWindowViewModel viewModel;
    private readonly Profile streamProfile;
    private readonly ConsoleEntry host;
    private readonly RemoteConsole? remote;
    private readonly bool autoRegister;
    private readonly int? udpBindings;
    private readonly SessionOptions options;
    private readonly VideoSettings videoSettings;
    private readonly (byte[] RegKey, byte[] Key, string Pin) credentials;
    private readonly bool passive;
    private readonly int disabledTracks;
    private readonly bool showStats;
    private readonly int lossWarning;
    private readonly string micDevice;
    private readonly bool startMic;
    private readonly DualSenseSettings padSettings;
    private readonly DispatcherTimer lossTimer = new() { Interval = TimeSpan.FromMilliseconds(200), };
    private readonly Queue<double> lossSamples = new(11);
    private double averageLoss;
    private WindowState previousWindowState;
    private readonly ConsoleDevice console;
    private readonly StreamLifecycle lifecycle;
    private readonly StreamPower power = new();
    private bool exitConfirmed;
    private bool sleepRequested;
    private bool ended;
    private bool cancelRequested;
    private string storedPin;
    private Form? loginDialog;
    private bool loginCancelled;
    private readonly StreamVideoView videoView;
    private readonly StreamInput? input;
    private long framesPresented;
    private bool firstFramePresented;
    private long nextControlsCheck;
    private long lastSample;
    private bool audioReady;
    private int deviceFailures;
    private readonly Stopwatch frameClock = Stopwatch.StartNew();
    private WindowsVideoSession? Video => console.Current?.Video;
    private bool PreparingRemote => console.Current is { Remote: not null, Network: null };
    private PictureMode Mode => (PictureMode)ModeBox.SelectedIndex;
    private bool HasSession => Session != null;
    private bool VideoEnabled => (disabledTracks & 2) == 0;
    private bool AudioEnabled => (disabledTracks & 1) == 0;
    private double Bitrate => Session?.Bitrate ?? 0;
    internal string? EndMessage { get; private set; }
    internal Task Stopped => lifecycle.Stopped;
    internal bool Released => console.Current == null && !videoView.HasSurface && Stopped.IsCompletedSuccessfully;
    internal bool Canceled => cancelRequested;
    internal LocalControl? ControlChannel => Session?.Control;
    internal LocalSession? Session => console.Session;
    internal VideoPacketReceiver? Receiver => Video?.Receiver;
    internal WindowsAudio? Audio => console.Current?.Audio;
    internal int DeviceFailures => deviceFailures;
    internal bool RemoteReady => console.Current?.Remote?.DataReady == true;
    internal WindowsCodec? Codec => Video?.Codec;
    internal (uint Width, uint Height) Resolution => videoView.Resolution;
    internal ulong Lost => Session?.Lost ?? 0;

    internal event Action? StreamConnected;

    internal event Action? PowerChangeSent;

    internal event Action? PresentationCompleted;

    internal event Action<int>? ConnectionStage;

    internal StreamWindow(Profile profile, ConsoleEntry host, RemoteConsole? remote = null, bool autoRegister = false, VideoSettings? playbackOverride = null, bool includeAudio = true, int? udpBindings = null)
    {
        viewModel = new StreamWindowViewModel(FocusMenuOrScreen);
        DataContext = viewModel;
        InitializeComponent();

        streamProfile = profile;
        this.host = host;
        lifecycle = new StreamLifecycle(host.Mac);
        this.remote = remote;
        this.autoRegister = autoRegister;
        this.udpBindings = udpBindings;
        passive = playbackOverride != null;

        padSettings = DualSenseSettings.Read(profile);
        options = SessionOptions.Read(profile);
        micDevice = profile.Setting("audio_in_device", "");
        startMic = profile
            .Setting("start_mic_unmuted", "false")
            .Equals("true", StringComparison.OrdinalIgnoreCase);
        disabledTracks = profile.Number("audio_video_disabled", 0, 0, 3);
        if (passive)
        {
            startMic = false;
            disabledTracks = includeAudio ? 0 : 1;
            options = options with { Disconnect = "nothing" };
        }

        string context = (remote == null ? "local_" : "remote_") + (host.Ps5 ? "ps5" : "ps4");
        videoSettings = playbackOverride ?? VideoSettings.Read(profile, context);
        showStats = SessionOptions.Flag(profile, "show_stream_stats", false);
        lossWarning = profile.Number("wifi_dropped_notif_percent", 3, 0, 100);

        credentials = autoRegister
            ? (Array.Empty<byte>(), Array.Empty<byte>(), "")
            : profile.SessionKeys(host.Mac);
        console = new ConsoleDevice(host, credentials.RegKey, credentials.Key,
            viewModel.Progress, () => PowerChangeSent?.Invoke());
        storedPin = credentials.Pin;

        videoView = new StreamVideoView(Viewport);
        if (!passive)
        {
            bool mouseEnabled = !profile.Setting("mouse_touch_enabled", "true").Equals("false", StringComparison.OrdinalIgnoreCase);
            input = new StreamInput(Viewport, mouseEnabled, GetInputFocus, () => Screen.Focus(), TogglePadMicrophone);
        }
        ConfigureLossTimer();
        ConfigureWindow(profile);
        ConfigureDisplay(profile);
        ConfigureVolume(profile);
        RegisterWindowEvents();
    }

    private void ConfigureLossTimer()
    {
        lossTimer.Tick += (_, _) =>
        {
            if (ControlChannel is { } channel)
                SampleLoss(100 * channel.Datagrams.Stats.LastLoss);
        };
    }

    private void ConfigureWindow(Profile profile)
    {
        Title = "ChikaiSharp · " + host.Name;
        bool startFullscreen = !passive && profile.Setting("window_type", "Windowed") == "Fullscreen";
        SourceInitialized += (_, _) =>
        {
            WindowPlacement.SizeForVideo(this, ControlsBar);
            if (startFullscreen)
                ToggleFullscreen();
        };

        if (SessionOptions.Flag(profile, "fullscreen_doubleclick", false))
            Viewport.PreviewMouseLeftButtonDown += HandleViewportDoubleClick;
    }

    private void HandleViewportDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
            return;
        ToggleFullscreen();
        e.Handled = true;
    }

    private void RegisterWindowEvents()
    {
        PreviewKeyDown += HandleShortcut;
        Closing += HandleClosing;
        Loaded += async (_, _) => await lifecycle.StartAsync(ConnectAsync);
        Activated += (_, _) => UpdateStatusDisplay();
        LocationChanged += (_, _) =>
        {
            LossPopup.IsOpen = false;
            RecenterConnectionPopup();
        };
        Deactivated += (_, _) =>
        {
            ConnectionPopup.IsOpen = false;
            LossPopup.IsOpen = false;
            input?.Deactivate();
        };
        Closed += HandleClosed;
    }

    private void ConfigureVolume(Profile profile)
    {
        Volume.Value = profile.PlaybackVolume;
        Volume.Level.ValueChanged += (_, _) =>
        {
            if (HasSession && !ended)
                Audio?.Volume(Volume.Value / 128f);
            try
            {
                profile.PlaybackVolume = Volume.Value;
            }
            catch (Exception ex)
            {
                viewModel.Warn("音量设置保存失败 · " + ex.Message);
            }
        };
        Volume.Level.PreviewMouseLeftButtonUp += (_, _) =>
            Dispatcher.InvokeAsync(() => Screen.Focus());
    }

    private void HandleShortcut(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers != ModifierKeys.None || key is not (Key.Escape or Key.F10 or Key.F11))
            return;

        e.Handled = true;

        if (e.IsRepeat)
            return;

        if (key == Key.F10)
        {
            viewModel.ToggleMenuCommand.Execute(null);
            return;
        }

        if (key == Key.F11)
        {
            Fullscreen_Click(this, e);
            return;
        }

        if (!PrepareDisconnect(confirmExit: true) || !IsVisible)
            return;

        exitConfirmed = true;
        try
        {
            Close();
        }
        finally
        {
            exitConfirmed = false;
        }
    }

    private bool PrepareDisconnect(bool confirmExit)
    {
        if (sleepRequested && !ended && HasSession)
            return false;

        bool canSleep = console.Connected && !ended && HasSession && !loginCancelled;
        bool sleep = canSleep && options.Disconnect == "sleep";
        if (canSleep && options.Disconnect == "ask")
        {
            var answer = Prompt.Show(
                this,
                "退出串流并让主机待机？\n选择“否”仅断开连接，选择“取消”继续串流。",
                "退出串流",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question,
                confirmExit ? MessageBoxResult.Cancel : MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel)
                return false;
            sleep = answer == MessageBoxResult.Yes;
        }
        else if (confirmExit)
        {
            var answer = Prompt.Show(
                this,
                sleep ? "退出串流并让主机待机？" : "确定退出当前串流？",
                "退出串流",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question,
                MessageBoxResult.Cancel);
            if (answer != MessageBoxResult.OK)
                return false;
        }
        if (sleep && !ended && HasSession)
        {
            RequestSleep();
            return false;
        }
        return true;
    }

    private void RequestSleep()
    {
        if (sleepRequested || ended || !HasSession)
            return;

        int error = console.Standby();
        if (error != 0)
        {
            Report(error);
            return;
        }

        sleepRequested = true;
        viewModel.Stop("已请求待机，正在等待主机断开连接…");
        viewModel.UseAutomaticMenu();
        viewModel.UpdateMenu(true);
        PowerChangeSent?.Invoke();
    }

    private void HandleClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!PreparingRemote)
        {
            if (!exitConfirmed)
                e.Cancel = !PrepareDisconnect(confirmExit: false);
            return;
        }
        e.Cancel = true;
        if (cancelRequested)
            return;
        cancelRequested = true;
        viewModel.Progress("正在取消 PSN 连接…");
        lifecycle.CancelAttempt();
    }

    private void HandleClosed(object? sender, EventArgs e)
    {
        ended = true;
        lifecycle.Dispose();
        _ = ReleaseSessionAsync();
    }

    private Task<string> LoginAsync(CancellationToken cancel)
    {
        if (passive)
            return Task.FromResult(streamProfile.Setting("psn_auth_token", ""));

        return PsnLogin.ConnectionToken(this, streamProfile, cancel);
    }

    private void StartSession(LocalSessionRequest local, byte[] regKey, byte[] sessionKey, string outputDevice)
    {
        var settings = videoSettings;
        var session = console.Current ?? throw new InvalidOperationException("串流会话尚未创建。");
        session.Token.ThrowIfCancellationRequested();
        if (VideoEnabled)
        {
            videoView.Start(session, settings.FPS, SessionOptions.Flag(streamProfile, "vsync", false),
                UpdateStatusDisplay, FramePresented,
                message => HandleSessionEvent(session, SessionEvent.Ended, message));
        }
        storedPin = credentials.Pin;
        void DeviceError(string message)
        {
            if (Interlocked.Increment(ref deviceFailures) != 1)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                if (session == console.Current)
                    viewModel.Warn("音频或手柄 · " + message);
            });
        }

        deviceFailures = 0;
        session.StartDevices(
            streamProfile,
            padSettings,
            host.Ps5,
            passive,
            AudioEnabled,
            outputDevice,
            (float)(Volume.Value / 128f),
            DeviceError);
        session.StartNetwork(
            local,
            regKey,
            sessionKey,
            host.Ps5,
            settings,
            options,
            (kind, detail) => Dispatcher.BeginInvoke(() => HandleSessionEvent(session, (SessionEvent)kind, detail)));

        input?.Start(session);
        CompositionTarget.Rendering += Render;
        Screen.Focus();
    }

    private Task ConnectToConsoleAsync(CancellationToken cancel)
    {
        string outputDevice = streamProfile.AudioOutputDevice;
        void Start(LocalSessionRequest request, byte[] registration, byte[] key) =>
            StartSession(request, registration, key, outputDevice);

        if (remote == null)
            return console.ConnectAsync(Start, ReleaseSessionAsync, cancel);

        return console.ConnectRemoteAsync(
            streamProfile, remote, autoRegister, udpBindings,
            LoginAsync,
            stage => ConnectionStage?.Invoke(stage),
            Start, cancel);
    }

    private async Task ConnectAsync(CancellationToken cancel)
    {
        viewModel.BeginConnection();
        try
        {
            await lifecycle.WaitForReleaseAsync(console.WaitingForRelease, cancel);
            cancel.ThrowIfCancellationRequested();
            await ConnectToConsoleAsync(cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The stream window was closed while waiting for power or service readiness.
        }
        catch (SessionBusyException)
        {
            viewModel.Stop("等待会话释放超时，主机的远程游玩仍在使用中。");
            if (passive)
                _ = Dispatcher.BeginInvoke(Close);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (HasSession)
                await ReleaseSessionAsync();
            viewModel.Stop(
                remote == null ? ex.Message
                : ex is TimeoutException or OperationCanceledException ? "PSN 连接超时。"
                : $"PSN 连接失败 · {ex.GetType().Name}");
            if (passive)
            {
                EndMessage = ex is TimeoutException && ex.Message.StartsWith("PSN UDP:", StringComparison.Ordinal)
                    ? ex.Message
                    : viewModel.Status;
                _ = Dispatcher.BeginInvoke(Close);
            }
        }
        finally
        {
            if (!HasSession && console.Current != null)
                await ReleaseSessionAsync();
            if ((!HasSession || cancel.IsCancellationRequested) && viewModel.Connecting)
                viewModel.Stop();
            if (cancelRequested)
                Close();
        }
    }

    private static bool IsConnectionError(Exception error) => error is
        System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException
        or System.Net.Sockets.SocketException or System.IO.IOException or System.IO.InvalidDataException
        or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException
        or PsnAuthorizationExpiredException or TimeoutException or OperationCanceledException
        or UnauthorizedAccessException or COMException or NotSupportedException
        or FormatException or InvalidOperationException or ArgumentException
        or KeyNotFoundException or IndexOutOfRangeException or OverflowException;

    private void UpdateStatusDisplay()
    {
        bool playback = firstFramePresented || Restricted.Visibility == Visibility.Visible
            || VideoDisabled.Visibility == Visibility.Visible;
        PlaybackStatus.Visibility = playback ? Visibility.Visible : Visibility.Hidden;
        // The native video window covers WPF siblings even before the first frame.
        CenterStatus.Visibility = !playback && !videoView.HasSurface ? Visibility.Visible : Visibility.Collapsed;
        ConnectionPopup.IsOpen = !playback && videoView.HasSurface && IsActive && !ended;
    }

    private void RecenterConnectionPopup()
    {
        if (!ConnectionPopup.IsOpen)
            return;
        ConnectionPopup.HorizontalOffset = 1;
        ConnectionPopup.HorizontalOffset = 0;
    }

    private void FramePresented()
    {
        framesPresented++;
        PresentationCompleted?.Invoke();
        if (firstFramePresented)
            return;
        firstFramePresented = true;
        viewModel.FirstFrame();
        UpdateStatusDisplay();
    }

    private Task ReleaseSessionAsync()
    {
        power.Restore();
        if (console.Current == null)
            return Stopped;

        input?.Stop();
        string? finalMac = ended && HasSession ? console.Mac : null;
        var stopping = console.DisconnectAsync();
        lifecycle.TrackRelease(videoView.RemoveAsync(stopping), finalMac);
        sleepRequested = false;
        lossTimer.Stop();
        lossSamples.Clear();
        averageLoss = 0;
        LossPopup.IsOpen = false;
        firstFramePresented = false;
        viewModel.UseAutomaticMenu();
        viewModel.UpdateMenu(true);
        if (loginDialog?.IsVisible == true)
            loginDialog.Close();
        SetRestricted(false);
        VideoDisabled.Visibility = Visibility.Collapsed;
        UpdateStatusDisplay();
        CompositionTarget.Rendering -= Render;
        return Stopped;
    }

    private void HandleSessionEvent(StreamingSession session, SessionEvent kind, string? detail)
    {
        if (ended || !console.Accept(session, kind, detail))
            return;

        switch (kind)
        {
            case SessionEvent.ConnectingData:
                viewModel.Progress("控制连接已建立，正在建立 PSN 数据连接…");
                break;

            case SessionEvent.DataReady:
                viewModel.Progress("PSN 数据连接已建立，正在启动串流…");
                break;

            case SessionEvent.Connected:
                HandleConnected();
                break;

            case SessionEvent.Restricted:
                SetRestricted(true);
                break;

            case SessionEvent.Unrestricted:
                SetRestricted(false);
                break;

            case SessionEvent.Pin:
                HandlePinRequest(session, retry: detail != null);
                break;

            case SessionEvent.Busy:
            case SessionEvent.StartFailed:
            case SessionEvent.Canceled:
            case SessionEvent.Ended:
                HandleSessionEnd(kind, detail);
                break;

            case SessionEvent.AudioReady:
                viewModel.MicrophoneAvailable = true;
                if (!audioReady && startMic)
                    SetMicrophone(true);
                audioReady = true;
                break;

            case SessionEvent.AudioError:
                viewModel.Warn("音频设备 · " + detail);
                break;

            case SessionEvent.AudioFallback:
                viewModel.Warn($"无法打开 {detail}，已使用系统默认音频设备。");
                break;
        }
    }

    private void HandleConnected()
    {
        if (SessionOptions.Flag(streamProfile, "prevent_sleep", true))
            power.KeepAwake();
        lossTimer.Start();
        viewModel.Connected(disabledTracks, firstFramePresented);
        if (!VideoEnabled)
        {
            viewModel.VideoNotice = (AudioEnabled ? "视频已关闭。" : "音频和视频已关闭。")
                + "\n要恢复画面，请在主界面的“串流设置 → 串流内容”中选择“音频和视频”或“仅视频”，然后重新连接。";
            VideoDisabled.Visibility = Visibility.Visible;
            UpdateStatusDisplay();
        }

        StreamConnected?.Invoke();
        if (VideoEnabled && SessionOptions.Flag(streamProfile, "hide_cursor", true))
            Viewport.Cursor = Cursors.None;
    }

    private void HandlePinRequest(StreamingSession session, bool retry)
    {
        if (passive)
        {
            Close();
            return;
        }
        if (loginDialog != null)
            return;

        string pin = storedPin;
        storedPin = "";
        if (retry || pin.Length != 4 || !pin.All(char.IsAsciiDigit))
        {
            viewModel.UseAutomaticMenu();
            UpdateControls();
            loginDialog = new Form(this, retry ? "PIN 有误，请重试" : "主机登录", "发送");
            try
            {
                var input = loginDialog.Pin("4 位主机登录 PIN");
                bool accepted = loginDialog.Accept();
                if (session != console.Current || ended)
                    return;
                if (!accepted)
                {
                    loginCancelled = true;
                    Close();
                    return;
                }
                pin = input.Password;
            }
            finally
            {
                loginDialog = null;
            }
        }

        if (HasSession && !ended)
            Report(console.Login(pin));
    }

    private void HandleSessionEnd(SessionEvent kind, string? detail)
    {
        ended = true;
        Viewport.ClearValue(CursorProperty);
        viewModel.MicrophoneAvailable = false;
        _ = ReleaseSessionAsync();
        EndMessage = "连接结束 · " + detail;
        viewModel.Stop(EndMessage);
        if (kind == SessionEvent.Canceled)
            Close();
        else
            _ = ReturnAfterError(lifecycle.Token);
    }

    private void SetRestricted(bool restricted)
    {
        if (
            !VideoEnabled
            || restricted == (Restricted.Visibility == Visibility.Visible)
        )
            return;
        if (restricted)
        {
            viewModel.UseAutomaticMenu();
            // A D3D11 child HWND covers WPF siblings while visible.
            Viewport.Visibility = Visibility.Hidden;
            Restricted.Visibility = Visibility.Visible;
            RestrictedHome.Focus();
        }
        else
        {
            Restricted.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Visible;
            if (IsActive && !ended)
                Screen.Focus();
        }
        UpdateStatusDisplay();
    }

    private async Task ReturnAfterError(CancellationToken cancel)
    {
        try
        {
            await Task.Delay(2000, cancel);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (IsVisible)
            Close();
    }

    private void SampleLoss(double loss)
    {
        if (lossSamples.Count == 11)
            lossSamples.Dequeue();
        lossSamples.Enqueue(loss);
        averageLoss = lossSamples.Average();
        UpdateVideoWarning(averageLoss);
    }

    private void UpdateVideoWarning(double loss)
    {
        string? recovery = Restricted.Visibility == Visibility.Visible ? null : Video?.RecoveryStatus;
        if (
            (recovery == null && (lossWarning <= 0 || loss <= lossWarning))
            || ended
            || !IsActive
            || WindowState == WindowState.Minimized
        )
        {
            LossPopup.IsOpen = false;
            return;
        }
        viewModel.PacketLoss = recovery ?? $"网络丢包 {loss:F1}%";
        LossPopup.HorizontalOffset = Math.Max(
            0,
            Viewport.ActualWidth - ((FrameworkElement)LossPopup.Child).Width - 12);
        LossPopup.IsOpen = true;
    }

    private void Render(object? sender, EventArgs args)
    {
        if (!HasSession || ended)
            return;
        if (frameClock.Elapsed.TotalSeconds >= 1)
        {
            UpdateVideoWarning(averageLoss);
            string fps =
                $"{(framesPresented - lastSample) / frameClock.Elapsed.TotalSeconds:F1} fps";
            viewModel.Statistics =
                showStats && Video is { } video
                    ? $"{fps} · Windows {video.CodecName} · {Bitrate:F1} Mbps · 丢包 {averageLoss:F1}%"
                        + $" · 丢失 {Lost} 帧 · 本地跳过 {video.Skipped} 帧 · 解码队列 {video.Pending} 帧"
                    : fps;
            lastSample = framesPresented;
            frameClock.Restart();
        }
    }

    private void ConfigureDisplay(Profile profile)
    {
        var culture = CultureInfo.InvariantCulture;
        bool valid = double.TryParse(
            profile.Setting("zoom_factor", "-1"),
            NumberStyles.Float,
            culture,
            out double value);
        ZoomSlider.Value = valid && double.IsFinite(value) ? Math.Clamp(value, -1, 4) : -1;
        ModeBox.SelectedIndex = (int)PictureMode.Fit;

        void DisplayChanged()
        {
            ZoomTools.Visibility =
                Mode == PictureMode.Zoom ? Visibility.Visible : Visibility.Collapsed;
            viewModel.ZoomLabel =
                ZoomSlider.Value == -1 ? "无黑边" : $"{Math.Pow(2, ZoomSlider.Value):0.00}×";
            videoView.SetDisplay(Mode, ZoomSlider.Value);
        }
        ModeBox.SelectionChanged += (_, _) => DisplayChanged();
        ModeBox.DropDownClosed += (_, _) => Screen.Focus();
        ZoomSlider.ValueChanged += (_, _) =>
        {
            DisplayChanged();
            try
            {
                profile.Set("zoom_factor", ZoomSlider.Value.ToString("F2", culture));
            }
            catch (Exception ex)
            {
                viewModel.Warn("缩放设置保存失败 · " + ex.Message);
            }
        };
        Viewport.SizeChanged += (_, _) =>
        {
            videoView.LayoutPicture();
            RecenterConnectionPopup();
        };
        Viewport.MouseLeftButtonDown += (_, _) => Screen.Focus();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(videoView.LayoutPicture);
        DisplayChanged();
    }

    private void Report(int error)
    {
        if (error != 0)
            viewModel.Warn("控制命令发送失败。");
    }

    private void SetMicrophone(bool enable)
    {
        if (ended || !HasSession || Audio == null)
            return;

        int error = console.SetMicrophone(enable, micDevice, out bool active);
        Report(error);
        viewModel.MicrophoneOn = active;
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        SetMicrophone(!viewModel.MicrophoneOn);
        Screen.Focus();
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (HasSession && !ended)
            Report(console.PressHome());
        if (Restricted.IsVisible)
            RestrictedHome.Focus();
        else
            Screen.Focus();
    }

    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        if (
            HasSession
            && !ended
            && !sleepRequested
            && Prompt.Show(this, "让主机进入待机模式？", "主机待机", MessageBoxButton.YesNo)
                == MessageBoxResult.Yes
        )
            RequestSleep();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e) => Close();

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
        Screen.Focus();
    }

    private void ToggleFullscreen()
    {
        if (WindowStyle == WindowStyle.None)
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = previousWindowState;
        }
        else
        {
            previousWindowState = WindowState;
            // Re-maximize after removing the frame so Windows recalculates the full monitor bounds.
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        UpdateControls();
    }

    [DllImport("user32")]
    private static extern bool GetCursorPos(out CursorPoint position);

    private void UpdateControls()
    {
        if (viewModel.MenuOverride.HasValue)
            return;
        bool visible =
            WindowStyle != WindowStyle.None
            || !firstFramePresented
            || viewModel.KeepMenuVisible
            || Restricted.Visibility == Visibility.Visible
            || showStats
            || ControlsBar.IsKeyboardFocusWithin;
        if (!visible && GetCursorPos(out var cursor))
        {
            Point point = PointFromScreen(new Point(cursor.X, cursor.Y));
            double margin = ControlsBar.IsVisible ? ControlsBar.ActualHeight + 8 : 24;
            visible =
                point.X >= 0
                && point.X <= ActualWidth
                && point.Y >= ActualHeight - margin
                && point.Y <= ActualHeight;
        }
        viewModel.UpdateMenu(visible);
    }

    private void FocusMenuOrScreen(bool show)
    {
        if (show)
            ModeBox.Focus();
        else if (Restricted.IsVisible)
            RestrictedHome.Focus();
        else
            Screen.Focus();
    }

    private int GetInputFocus()
    {
        if (WindowStyle == WindowStyle.None && Environment.TickCount64 >= nextControlsCheck)
        {
            nextControlsCheck = Environment.TickCount64 + 120;
            UpdateControls();
        }
        if (!IsEnabled || Restricted.IsVisible || OwnedWindows.Count != 0 || viewModel.MenuOverride == true)
            return 0;
        return IsActive ? 1 : padSettings.Background ? 3 : 0;
    }

    private void TogglePadMicrophone()
    {
        if (audioReady)
            SetMicrophone(!viewModel.MicrophoneOn);
    }
}