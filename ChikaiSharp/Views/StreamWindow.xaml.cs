using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;
using ChikaiSharp.Views.Controls;
using ChikaiSharp.Views.Dialogs;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ChikaiSharp.Views;

public partial class StreamWindow : Window
{
    private enum PictureMode
    {
        Fit,
        Stretch,
        Zoom,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    private const string WaitingForVideo = "已连接 · 正在等待第一帧画面…";
    private static (string Mac, long Timestamp, Task Stopped)? lastClose;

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

    private readonly DispatcherTimer lossTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200),
    };

    private readonly Queue<double> lossSamples = new(11);
    private double averageLoss;
    private WindowState previousWindowState;

    private readonly ConsoleDevice console;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? attempt;
    private Task connectionTask = Task.CompletedTask;
    private int powerGeneration;
    private bool suspended;
    private bool exitConfirmed;
    private bool sleepRequested;
    private bool ended;
    private bool cancelRequested;
    private string storedPin;
    private Form? loginDialog;
    private bool loginCancelled;

    private VideoSurface? windowsSurface;
    private Task stopped = Task.CompletedTask;
    private uint videoWidth;
    private uint videoHeight;
    private long framesPresented;
    private bool firstFramePresented;
    private long nextControlsCheck;
    private long lastSample;

    private bool? restoreMic;
    private bool audioReady;
    private int deviceFailures;

    private readonly DispatcherTimer padTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(8),
    };

    private readonly Stopwatch frameClock = Stopwatch.StartNew();
    private readonly int?[] contacts = new int?[2];
    private readonly bool[] contactClicks = new bool[2];
    private bool mouseClick;
    private long lastTap = -1000;

    private WindowsVideoSession? Video => console.Current?.Video;

    private WindowsPad? Pad => console.Current?.Pad;

    private bool PreparingRemote => console.Current is { Remote: not null, Network: null };

    private PictureMode Mode => (PictureMode)ModeBox.SelectedIndex;
    private bool HasSession => Session != null;
    private double Bitrate => Session?.Bitrate ?? 0;
    private bool TouchpadPressed => mouseClick || contactClicks.Contains(true);

    private string ConnectedStatus =>
        disabledTracks switch
        {
            1 => "已连接 · 音频已关闭",
            2 => "已连接 · 视频已关闭",
            3 => "已连接 · 音频和视频已关闭",
            _ => "已连接",
        };

    internal string? EndMessage
    {
        get;
        private set;
    }

    internal Task Stopped => stopped;

    internal bool Released => console.Current == null && windowsSurface == null && stopped.IsCompletedSuccessfully;

    internal bool Canceled => cancelRequested;
    internal LocalControl? ControlChannel => Session?.Control;
    internal LocalSession? Session => console.Session;
    internal VideoPacketReceiver? Receiver => Video?.Receiver;
    internal WindowsAudio? Audio => console.Current?.Audio;
    internal int DeviceFailures => deviceFailures;
    internal bool RemoteReady => console.Current?.Remote?.DataReady == true;
    internal WindowsCodec? Codec => Video?.Codec;
    internal (uint Width, uint Height) Resolution => (videoWidth, videoHeight);
    internal ulong Lost => Session?.Lost ?? 0;

    internal event Action? StreamConnected;

    internal event Action? PowerChangeSent;

    internal event Action? PresentationCompleted;

    internal event Action<int>? ConnectionStage;

    internal StreamWindow(
        Profile profile,
        ConsoleEntry host,
        RemoteConsole? remote = null,
        bool autoRegister = false,
        VideoSettings? playbackOverride = null,
        bool includeAudio = true,
        int? udpBindings = null)
    {
        viewModel = new StreamWindowViewModel(FocusMenuOrScreen);
        DataContext = viewModel;
        InitializeComponent();
        streamProfile = profile;
        this.host = host;
        this.remote = remote;
        this.autoRegister = autoRegister;
        this.udpBindings = udpBindings;
        padSettings = DualSenseSettings.Read(profile);
        padTimer.Tick += (_, _) => PollPad();
        lossTimer.Tick += (_, _) =>
        {
            if (ControlChannel is { } channel)
                SampleLoss(100 * channel.Datagrams.Stats.LastLoss);
        };
        options = SessionOptions.Read(profile);
        micDevice = profile.Setting("audio_in_device", "");
        startMic = profile
            .Setting("start_mic_unmuted", "false")
            .Equals("true", StringComparison.OrdinalIgnoreCase);
        disabledTracks = profile.Number("audio_video_disabled", 0, 0, 3);
        passive = playbackOverride != null;
        if (passive)
        {
            startMic = false;
            disabledTracks = includeAudio ? 0 : 1;
            options = options with
            {
                Disconnect = "nothing"
            };
        }
        else
            ConfigurePointer(profile);
        Title = "ChikaiSharp · " + host.Name;
        bool startFullscreen = !passive && profile.Setting("window_type", "Windowed") == "Fullscreen";
        string context = (remote == null ? "local_" : "remote_") + (host.Ps5 ? "ps5" : "ps4");
        videoSettings = playbackOverride ?? VideoSettings.Read(profile, context);
        SourceInitialized += (_, _) =>
        {
            StreamGeometry.SizeForVideo(this, ControlsBar);
            if (startFullscreen)
                ToggleFullscreen();
        };
        showStats = SessionOptions.Flag(profile, "show_stream_stats", false);
        lossWarning = profile.Number("wifi_dropped_notif_percent", 3, 0, 100);
        if (SessionOptions.Flag(profile, "fullscreen_doubleclick", false))
            Viewport.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    ToggleFullscreen();
                    e.Handled = true;
                }
            };
        ConfigureDisplay(profile);
        ConfigureVolume(profile);
        credentials = autoRegister
            ? (Array.Empty<byte>(), Array.Empty<byte>(), "")
            : profile.SessionKeys(host.Mac);
        console = new ConsoleDevice(host, credentials.RegKey, credentials.Key,
            text => viewModel.Status = text, () => PowerChangeSent?.Invoke());
        storedPin = credentials.Pin;

        SourceInitialized += (_, _) =>
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(PowerMessage);
        PreviewKeyDown += HandleShortcut;
        Closing += HandleClosing;
        Loaded += (_, _) => connectionTask = ConnectAsync(false);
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
            if (!passive && HasSession && !ended)
                SubmitPad(0);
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
                viewModel.Status = "音量设置保存失败 · " + ex.Message;
            }
        };
        Volume.Level.PreviewMouseLeftButtonUp += (_, _) =>
            Dispatcher.InvokeAsync(() => Screen.Focus());
    }

    private nint PowerMessage(nint window, int message, nint code, nint data, ref bool handled)
    {
        const int powerBroadcast = 0x0218,
            suspend = 4,
            resumeSuspend = 7,
            resumeAutomatic = 18;
        if (message != powerBroadcast || ended)
            return 0;
        if (code == suspend && (console.Connected || !connectionTask.IsCompleted || suspended))
        {
            if (audioReady)
                restoreMic = viewModel.MicrophoneOn;
            suspended = true;
            powerGeneration++;
            attempt?.Cancel();
            if (
                HasSession
                && console.Connected
                && streamProfile.Setting("suspend_action", "nothing") == "sleep"
            )
                RequestSleep();
            if (!PreparingRemote)
                _ = ReleaseSessionAsync();
            viewModel.MicrophoneOn = audioReady = false;
            viewModel.MicrophoneAvailable = false;
            viewModel.Status = "电脑即将睡眠，恢复后重新连接。";
            viewModel.Connecting = false;
        }
        else if ((code == resumeSuspend || code == resumeAutomatic) && suspended)
        {
            suspended = false;
            int generation = powerGeneration;
            Dispatcher.InvokeAsync(async () =>
            {
                await connectionTask;
                if (ended || suspended || generation != powerGeneration)
                    return;
                connectionTask = ConnectAsync(true);
                await connectionTask;
            });
        }
        return 0;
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
        viewModel.Status = "已请求待机，正在等待主机断开连接…";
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
        viewModel.Status = "正在取消 PSN 连接…";
        attempt?.Cancel();
    }

    private void HandleClosed(object? sender, EventArgs e)
    {
        bool hadSession = HasSession;
        ended = true;
        lifetime.Cancel();
        lifetime.Dispose();
        _ = ReleaseSessionAsync();
        if (hadSession)
            lastClose = (host.Mac, Stopwatch.GetTimestamp(), Stopped);
    }

    private async Task WaitForPreviousWindowAsync(CancellationToken cancel)
    {
        if (lastClose is { } recent
            && recent.Mac.Equals(host.Mac, StringComparison.OrdinalIgnoreCase)
            && (!recent.Stopped.IsCompleted
                || Stopwatch.GetElapsedTime(recent.Timestamp) < TimeSpan.FromSeconds(20)))
        {
            console.WaitingForRelease();
            await recent.Stopped.WaitAsync(TimeSpan.FromSeconds(20), cancel);
            var remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(recent.Timestamp);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, cancel);
        }
    }

    private Task<string> LoginAsync(bool resuming, CancellationToken cancel)
    {
        if (passive)
            return Task.FromResult(streamProfile.Setting("psn_auth_token", ""));

        return PsnLogin.ConnectionToken(this, streamProfile, resuming, cancel);
    }

    private void StartSession(
        LocalSessionRequest local,
        byte[] regKey,
        byte[] sessionKey,
        string outputDevice)
    {
        var settings = videoSettings;
        var session = console.Current ?? throw new InvalidOperationException("串流会话尚未创建。");
        session.Token.ThrowIfCancellationRequested();
        if ((disabledTracks & 2) == 0)
        {
            StartWindowsVideo(
                session,
                settings.FPS,
                SessionOptions.Flag(streamProfile, "vsync", false));
        }
        storedPin = credentials.Pin;
        void DeviceError(string message)
        {
            if (Interlocked.Increment(ref deviceFailures) != 1)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                if (session == console.Current)
                    viewModel.Status = "音频或手柄 · " + message;
            });
        }

        deviceFailures = 0;
        session.StartDevices(
            streamProfile,
            padSettings,
            host.Ps5,
            passive,
            (disabledTracks & 1) == 0,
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

        if (!passive)
            padTimer.Start();
        CompositionTarget.Rendering += Render;
        Screen.Focus();
    }

    private async Task ConnectAsync(bool resuming)
    {
        viewModel.Connecting = true;
        viewModel.Status = "正在连接…";
        using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        attempt = current;
        var cancel = current.Token;
        try
        {
            await stopped.WaitAsync(cancel);
            await WaitForPreviousWindowAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            string outputDevice = streamProfile.AudioOutputDevice;
            void Start(LocalSessionRequest request, byte[] registration, byte[] key)
            {
                StartSession(request, registration, key, outputDevice);
            }

            if (remote == null)
                await console.ConnectAsync(resuming, Start, ReleaseSessionAsync, cancel);
            else
                await console.ConnectRemoteAsync(
                    streamProfile,
                    remote,
                    autoRegister,
                    udpBindings,
                    token => LoginAsync(resuming, token),
                    stage => ConnectionStage?.Invoke(stage),
                    Start,
                    cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The stream window was closed while waiting for power or service readiness.
        }
        catch (SessionBusyException)
        {
            viewModel.Status = "等待会话释放超时，主机的远程游玩仍在使用中。";
            if (passive)
                _ = Dispatcher.BeginInvoke(Close);
        }
        catch (Exception ex)
            when (ex
                    is System.Net.Http.HttpRequestException
                        or System.Net.WebSockets.WebSocketException
                        or System.Net.Sockets.SocketException
                        or System.IO.IOException
                        or System.IO.InvalidDataException
                        or FormatException
                        or InvalidOperationException
                        or TimeoutException
                        or OperationCanceledException
                        or System.Security.Cryptography.CryptographicException
                        or System.Text.Json.JsonException
                        or ArgumentException
                        or UnauthorizedAccessException
                        or COMException
                        or NotSupportedException
                        or KeyNotFoundException
                        or IndexOutOfRangeException
                        or OverflowException
                        or PsnAuthorizationExpiredException
            )
        {
            if (HasSession)
                await ReleaseSessionAsync();
            viewModel.Status =
                remote == null ? ex.Message
                : ex is TimeoutException or OperationCanceledException ? "PSN 连接超时。"
                : $"PSN 连接失败 · {ex.GetType().Name}";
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
            if (!HasSession || cancel.IsCancellationRequested)
                viewModel.Connecting = false;
            attempt = null;
            if (cancelRequested)
                Close();
        }
    }

    private void UpdateStatusDisplay()
    {
        bool playback = firstFramePresented || Restricted.Visibility == Visibility.Visible
            || VideoDisabled.Visibility == Visibility.Visible;
        PlaybackStatus.Visibility = playback ? Visibility.Visible : Visibility.Hidden;
        // The native video window covers WPF siblings even before the first frame.
        CenterStatus.Visibility = !playback && windowsSurface == null ? Visibility.Visible : Visibility.Collapsed;
        ConnectionPopup.IsOpen = !playback && windowsSurface != null && IsActive && !ended;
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
        viewModel.Connecting = false;
        UpdateStatusDisplay();
        if (viewModel.Status == WaitingForVideo)
            viewModel.Status = ConnectedStatus;
    }

    private void StartWindowsVideo(StreamingSession session, int fps, bool sync)
    {
        windowsSurface = new VideoSurface
        {
            Width = Math.Max(1, Viewport.ActualWidth),
            Height = Math.Max(1, Viewport.ActualHeight),
            Focusable = false,
        };
        Viewport.Children.Add(windowsSurface);
        Viewport.UpdateLayout();
        UpdateStatusDisplay();
        void Post(Action action) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (!ended && session == console.Current && session.Video != null)
                    action();
            });

        session.StartVideo(
            windowsSurface.Handle,
            (uint)fps,
            sync,
            (width, height) => Post(() =>
            {
                videoWidth = width;
                videoHeight = height;
                LayoutPicture();
            }),
            () => Post(FramePresented),
            message => Post(() => HandleSessionEvent(session, SessionEvent.Ended, message)));
    }

    private async Task RemoveSurfaceAsync(VideoSurface surface, Task stopping)
    {
        surface.Visibility = Visibility.Collapsed;
        try
        {
            await stopping;
        }
        finally
        {
            Viewport.Children.Remove(surface);
            surface.Dispose();
        }
    }

    private Task ReleaseSessionAsync()
    {
        if (console.Current == null)
            return stopped;

        var surface = windowsSurface;
        windowsSurface = null;
        videoWidth = 0;
        videoHeight = 0;
        var stopping = console.DisconnectAsync();
        stopped = surface == null ? stopping : RemoveSurfaceAsync(surface, stopping);
        sleepRequested = false;
        lossTimer.Stop();
        lossSamples.Clear();
        averageLoss = 0;
        LossPopup.IsOpen = false;
        firstFramePresented = false;
        viewModel.UseAutomaticMenu();
        viewModel.UpdateMenu(true);
        padTimer.Stop();
        if (loginDialog?.IsVisible == true)
            loginDialog.Close();
        SetRestricted(false);
        VideoDisabled.Visibility = Visibility.Collapsed;
        UpdateStatusDisplay();
        CompositionTarget.Rendering -= Render;
        return stopped;
    }

    private void HandleSessionEvent(StreamingSession session, SessionEvent kind, string? detail)
    {
        if (ended || !console.Accept(session, kind, detail))
            return;
        if (passive && kind == SessionEvent.Pin)
        {
            Close();
            return;
        }
        switch (kind)
        {
            case SessionEvent.ConnectingData:
                viewModel.Status = "控制连接已建立，正在建立 PSN 数据连接…";
                break;

            case SessionEvent.DataReady:
                viewModel.Status = "PSN 数据连接已建立，正在启动串流…";
                break;

            case SessionEvent.Connected:
                lossTimer.Start();
                if ((disabledTracks & 2) != 0)
                {
                    viewModel.VideoNotice =
                        (disabledTracks == 3 ? "音频和视频已关闭。" : "视频已关闭。")
                        + "\n要恢复画面，请在主界面的“串流设置 → 串流内容”中选择“音频和视频”或“仅视频”，然后重新连接。";
                    VideoDisabled.Visibility = Visibility.Visible;
                    viewModel.Connecting = false;
                    UpdateStatusDisplay();
                }
                StreamConnected?.Invoke();
                if (
                    (disabledTracks & 2) == 0
                    && SessionOptions.Flag(streamProfile, "hide_cursor", true)
                )
                    Viewport.Cursor = Cursors.None;
                viewModel.Status =
                    (disabledTracks & 2) == 0 && !firstFramePresented
                        ? WaitingForVideo
                        : ConnectedStatus;
                break;

            case SessionEvent.Restricted:
                SetRestricted(true);
                break;

            case SessionEvent.Unrestricted:
                SetRestricted(false);
                break;

            case SessionEvent.Pin:
                if (loginDialog != null)
                    break;
                string pin = storedPin;
                storedPin = "";
                if (detail != null || pin.Length != 4 || !pin.All(char.IsAsciiDigit))
                {
                    viewModel.UseAutomaticMenu();
                    UpdateControls();
                    loginDialog = new Form(this, detail == null ? "主机登录" : "PIN 有误，请重试", "发送");
                    try
                    {
                        var input = loginDialog.Pin("4 位主机登录 PIN");
                        bool accepted = loginDialog.Accept();
                        if (session != console.Current || ended)
                            break;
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
                break;

            case SessionEvent.Busy:
            case SessionEvent.StartFailed:
            case SessionEvent.Canceled:
            case SessionEvent.Ended:
                ended = true;
                viewModel.Connecting = false;
                Viewport.ClearValue(CursorProperty);
                viewModel.MicrophoneAvailable = false;
                _ = ReleaseSessionAsync();
                viewModel.Status = EndMessage = "连接结束 · " + detail;
                if (kind == SessionEvent.Canceled)
                    Close();
                else
                    _ = ReturnAfterError(lifetime.Token);
                break;

            case SessionEvent.AudioReady:
                viewModel.MicrophoneAvailable = true;
                if (!audioReady && (restoreMic ?? startMic))
                    SetMicrophone(true);
                restoreMic = null;
                audioReady = true;
                break;

            case SessionEvent.AudioError:
                viewModel.Status = "音频设备 · " + detail;
                break;

            case SessionEvent.AudioFallback:
                viewModel.Status = $"无法打开 {detail}，已使用系统默认音频设备。";
                break;
        }
    }

    private void SetRestricted(bool restricted)
    {
        if (
            (disabledTracks & 2) != 0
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
            LayoutPicture();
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
                viewModel.Status = "缩放设置保存失败 · " + ex.Message;
            }
        };
        Viewport.SizeChanged += (_, _) =>
        {
            LayoutPicture();
            RecenterConnectionPopup();
        };
        Viewport.MouseLeftButtonDown += (_, _) => Screen.Focus();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(LayoutPicture);
        DisplayChanged();
    }

    private void LayoutPicture()
    {
        if (windowsSurface == null || Video is not { } video)
            return;
        double pixelsX = videoWidth,
            pixelsY = videoHeight;
        if (pixelsX <= 0 || pixelsY <= 0)
            return;
        double width = Viewport.ActualWidth,
            height = Viewport.ActualHeight;
        if (width <= 0 || height <= 0)
            return;
        double pictureWidth = width,
            pictureHeight = height;
        if (Mode != PictureMode.Stretch)
        {
            var dpi = VisualTreeHelper.GetDpi(Viewport);
            double sourceWidth = pixelsX / dpi.DpiScaleX;
            double sourceHeight = pixelsY / dpi.DpiScaleY;
            double scale =
                Mode == PictureMode.Fit ? Math.Min(width / sourceWidth, height / sourceHeight)
                : ZoomSlider.Value == -1 ? Math.Max(width / sourceWidth, height / sourceHeight)
                : Math.Pow(2, ZoomSlider.Value);
            pictureWidth = sourceWidth * scale;
            pictureHeight = sourceHeight * scale;
            // A 16:9 height rounded to a whole pixel can leave a subpixel gap on either axis.
            if (Mode == PictureMode.Fit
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
        video.SetCrop(
            videoWidth,
            videoHeight,
            new Vortice.RawRect(x, y, (int)pixelsX - x, (int)pixelsY - y));
        windowsSurface.Width = Math.Min(width, pictureWidth);
        windowsSurface.Height = Math.Min(height, pictureHeight);
        Canvas.SetLeft(windowsSurface, (width - windowsSurface.Width) / 2);
        Canvas.SetTop(windowsSurface, (height - windowsSurface.Height) / 2);
    }

    private void Report(int error)
    {
        if (error != 0)
            viewModel.Status = "控制命令发送失败。";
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
            || viewModel.Status != ConnectedStatus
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

    private void PollPad()
    {
        if (ended || !HasSession)
            return;
        if (WindowStyle == WindowStyle.None && Environment.TickCount64 >= nextControlsCheck)
        {
            nextControlsCheck = Environment.TickCount64 + 120;
            UpdateControls();
        }
        int focus =
            !IsEnabled
            || Restricted.IsVisible
            || OwnedWindows.Count != 0
            || viewModel.MenuOverride == true
                ? 0
            : IsActive ? 1
            : padSettings.Background ? 3
            : 0;
        SubmitPad(focus);
    }

    private void SubmitPad(int focus)
    {
        if (Pad is not { } pad)
            return;
        var state = pad.Poll(TouchpadPressed, focus, out bool toggleMic);
        Session?.Submit(state);
        if (toggleMic && audioReady)
            SetMicrophone(!viewModel.MicrophoneOn);
    }

    private void ConfigurePointer(Profile profile)
    {
        bool mouse = !profile
            .Setting("mouse_touch_enabled", "true")
            .Equals("false", StringComparison.OrdinalIgnoreCase);
        void Send(int slot, bool down, Point point)
        {
            if (!HasSession || ended || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0)
                return;
            Pad?.Pointer(
                slot,
                down,
                (float)(point.X / Viewport.ActualWidth),
                (float)(point.Y / Viewport.ActualHeight));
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