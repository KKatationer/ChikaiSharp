using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;
using ChikaiSharp.Views.Controls;
using ChikaiSharp.Views.Dialogs;
using ChikaiSharp.Views.Settings;

namespace ChikaiSharp.Views;

public partial class StreamWindow : Window
{
    private enum PictureMode
    {
        Fit,
        Stretch,
        Zoom,
    }

    private PictureMode Mode => (PictureMode)ModeBox.SelectedIndex;
    private WindowState previousWindowState;
    private readonly Size windowLimit = new(double.PositiveInfinity, double.PositiveInfinity);
    private readonly System.Windows.Threading.DispatcherTimer lossTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200),
    };
    private readonly Queue<double> lossSamples = new(11);
    private double averageLoss;

    [DllImport(Native.Library)]
    private static extern double wpf_interval_loss(nint handle);

    internal event Action? StreamConnected;
    internal event Action? PowerChangeSent;

    private int RequestSleep()
    {
        int error = wpf_sleep(handle);
        if (error == 0)
            PowerChangeSent?.Invoke();
        return error;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Status(int kind, nint detail);

    [DllImport(Native.Library)]
    private static extern int wpf_stream_open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host,
        int ps5,
        byte[] reg,
        byte[] session,
        int resolution,
        int fps,
        int rate,
        int codec,
        int volume,
        int bufferBytes,
        int disabled,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDevice,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string decoder,
        int requestIdr,
        float loss,
        nint decodeDevice,
        int speech,
        int noiseDb,
        int echoDb,
        nint remote,
        byte[] account,
        Status status,
        SessionLog.LogCallback logCallback,
        int logMask,
        out nint handle
    );

    [DllImport(Native.Library)]
    private static extern int wpf_microphone(
        nint handle,
        int enable,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string device
    );

    [DllImport(Native.Library)]
    private static extern void wpf_set_volume(nint handle, int volume);

    [DllImport(Native.Library)]
    private static extern void wpf_stream_close(nint handle);

    [DllImport(Native.Library)]
    private static extern int wpf_frame(
        nint handle,
        nint dest,
        int width,
        int height,
        int stride,
        out int w,
        out int h
    );

    [DllImport(Native.Library)]
    private static extern uint wpf_input(nint handle, int touchpadPressed, int active);

    [DllImport(Native.Library)]
    private static extern void wpf_pointer(nint handle, int slot, int down, float x, float y);

    [DllImport(Native.Library)]
    private static extern int wpf_login(nint handle, [MarshalAs(UnmanagedType.LPStr)] string pin);

    [DllImport(Native.Library)]
    private static extern int wpf_home(nint handle);

    [DllImport(Native.Library)]
    private static extern int wpf_sleep(nint handle);

    private Status? callback;
    private SessionLog? sessionLog;
    private int sessionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private TaskCompletionSource<string?>? startup;
    private nint handle;
    private nint pendingRemote;
    private bool cancelRequested;
    private WriteableBitmap? bitmap;
    private HdrSurface? hdr;
    private readonly Profile streamProfile;
    private string storedPin;
    private Form? loginDialog;
    private bool loginCancelled;
    private bool ended;
    internal string? EndMessage { get; private set; }

    [DllImport(Native.Library)]
    private static extern double wpf_statistics(
        nint handle,
        out ulong lost,
        out ulong replaced,
        out int pending,
        out ulong age
    );

    [DllImport(Native.Library)]
    private static extern void wpf_pad_options(nint handle, float hapticGain, float rumbleGain);

    private readonly System.Windows.Threading.DispatcherTimer padTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(8),
    };
    private readonly DualSenseSettings padSettings;
    private readonly bool showStats;
    private readonly int lossWarning;
    private bool resumingConnection;
    private bool connected;
    private readonly int disabledTracks;
    private long framesPresented;
    private bool firstFramePresented;
    private long nextControlsCheck;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X,
            Y;
    }

    [DllImport("user32")]
    private static extern bool GetCursorPos(out CursorPoint position);

    [DllImport(Native.Library)]
    private static extern double wpf_bitrate(nint handle);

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

    private string ConnectedStatus =>
        disabledTracks switch
        {
            1 => "已连接 · 音频已关闭",
            2 => "已连接 · 视频已关闭",
            3 => "已连接 · 音频和视频已关闭",
            _ => "已连接",
        };
    private const string WaitingForVideo = "已连接 · 正在等待第一帧画面…";

    private void FramePresented()
    {
        framesPresented++;
        if (firstFramePresented)
            return;
        firstFramePresented = true;
        if (viewModel.Status == WaitingForVideo)
            viewModel.Status = ConnectedStatus;
    }

    private int renderFailures;
    private bool rebuiltSwapchain,
        softwareRecovery;
    private Action? restartRenderer;
    private TimeSpan? previousTick;
    private long lastSample;
    private readonly Stopwatch frameClock = Stopwatch.StartNew();
    private readonly StreamWindowViewModel viewModel;
    private bool? restoreMic;
    private bool audioReady;
    private readonly string micDevice;
    private readonly bool startMic;
    private bool sleepRequested;

    internal StreamWindow(
        Profile profile,
        ConsoleEntry host,
        RemoteConsole? remote = null,
        bool autoRegister = false
    )
    {
        viewModel = new StreamWindowViewModel(FocusMenuOrScreen);
        DataContext = viewModel;
        InitializeComponent();
        streamProfile = profile;
        padSettings = DualSenseSettings.Read(profile);
        padTimer.Tick += (_, _) => PollPad();
        lossTimer.Tick += (_, _) =>
        {
            if (handle != 0)
                SampleLoss(wpf_interval_loss(handle));
        };
        foreach (var (key, label) in RenderSettings.Presets.Zip(RenderSettings.Labels))
        {
            var item = new MenuItem
            {
                Header = label,
                Tag = key,
                IsCheckable = true,
            };
            item.Click += (_, _) =>
            {
                try
                {
                    streamProfile.Set("placebo_preset", key);
                    hdr?.ApplySettings();
                }
                catch (Exception ex)
                {
                    viewModel.Status = ex.Message;
                }
                SyncPresetMenu();
            };
            PresetMenu.Items.Add(item);
        }
        SyncPresetMenu();
        var options = SessionOptions.Read(profile);
        micDevice = profile.Setting("audio_in_device", "");
        startMic = profile
            .Setting("start_mic_unmuted", "false")
            .Equals("true", StringComparison.OrdinalIgnoreCase);
        disabledTracks = profile.Number("audio_video_disabled", 0, 0, 3);
        ConfigurePointer(profile);
        Title = "ChikaiSharp · " + host.Name;
        string windowType = profile.Setting("window_type", "Fullscreen");
        string context = (remote == null ? "local_" : "remote_") + (host.Ps5 ? "ps5" : "ps4");
        var videoSettings = VideoSettings.Read(profile, context);
        if (windowType is "Selected Resolution" or "Custom Resolution")
        {
            int height = int.Parse(videoSettings.Resolution.TrimEnd('p'));
            Width =
                windowType == "Selected Resolution"
                    ? height * 16 / 9
                    : profile.Number("custom_resolution_width", 1920, 1, 9999);
            Height =
                windowType == "Selected Resolution"
                    ? height
                    : profile.Number("custom_resolution_length", 1080, 1, 9999);
        }
        if (windowType == "Custom Resolution")
        {
            windowLimit = new(Width, Height);
            MinWidth = Math.Min(MinWidth, Width);
            MinHeight = Math.Min(MinHeight, Height);
            MaxWidth = Width;
            MaxHeight = Height;
        }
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
        if (windowType == "Adjust Manually")
            StreamGeometry.Attach(this, () => profile, "stream_geometry");
        ConfigureDisplay(profile, windowType);
        Volume.Value = profile.PlaybackVolume;
        Volume.Level.ValueChanged += (_, _) =>
        {
            if (handle != 0 && !ended)
                wpf_set_volume(handle, Volume.Value);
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
        var credentials =
            autoRegister ? (RegKey: Array.Empty<byte>(), Key: Array.Empty<byte>(), Pin: "")
            : profile.SessionKeys(host.Mac);
        storedPin = credentials.Pin;
        var connectionTask = Task.CompletedTask;
        bool suspended = false;
        int powerGeneration = 0;
        CancellationTokenSource? attempt = null;
        restartRenderer = () =>
        {
            if (ended || suspended || handle == 0)
                return;
            if (softwareRecovery)
            {
                Event(3, "显示设备恢复失败。");
                return;
            }
            softwareRecovery = true;
            restoreMic = viewModel.MicrophoneOn;
            viewModel.Status = "正在重新初始化显示设备，使用软件解码恢复串流…";
            int generation = powerGeneration;
            attempt?.Cancel();
            ReleaseSession();
            connected = false;
            viewModel.MicrophoneOn = audioReady = false;
            viewModel.MicrophoneAvailable = false;
            if (hdr != null)
            {
                Viewport.Children.Remove(hdr);
                hdr.Dispose();
                hdr = null;
            }
            Dispatcher.InvokeAsync(async () =>
            {
                await connectionTask;
                if (ended || suspended || generation != powerGeneration)
                    return;
                connectionTask = ConnectAsync(true);
                await connectionTask;
            });
        };
        SourceInitialized += (_, _) =>
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(PowerMessage);

        nint PowerMessage(nint window, int message, nint code, nint data, ref bool handled)
        {
            const int powerBroadcast = 0x0218,
                suspend = 4,
                resumeSuspend = 7,
                resumeAutomatic = 18;
            if (message != powerBroadcast || autoRegister || ended)
                return 0;
            if (code == suspend && (connected || !connectionTask.IsCompleted || suspended))
            {
                if (audioReady)
                    restoreMic = viewModel.MicrophoneOn;
                suspended = true;
                powerGeneration++;
                attempt?.Cancel();
                if (pendingRemote != 0)
                    Psn.wpf_remote_cancel(pendingRemote);
                if (
                    handle != 0
                    && connected
                    && profile.Setting("suspend_action", "nothing") == "sleep"
                )
                    Report(RequestSleep());
                ReleaseSession();
                connected = false;
                viewModel.MicrophoneOn = audioReady = false;
                viewModel.MicrophoneAvailable = false;
                viewModel.Status = "电脑即将睡眠，恢复后重新连接。";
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
        bool exitConfirmed = false;
        PreviewKeyDown += (_, e) =>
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
        };

        bool PrepareDisconnect(bool confirmExit)
        {
            bool canSleep = connected && !ended && handle != 0 && !sleepRequested && !loginCancelled;
            bool sleep = canSleep && options.Disconnect == "sleep";
            if (canSleep && options.Disconnect == "ask")
            {
                var answer = Prompt.Show(
                    this,
                    "退出串流并让主机待机？\n选择“否”仅断开连接，选择“取消”继续串流。",
                    "退出串流",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question,
                    confirmExit ? MessageBoxResult.Cancel : MessageBoxResult.No
                );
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
                    MessageBoxResult.Cancel
                );
                if (answer != MessageBoxResult.OK)
                    return false;
            }
            if (sleep && !ended && handle != 0)
            {
                int error = RequestSleep();
                if (error != 0)
                {
                    Report(error);
                    return false;
                }
            }
            return true;
        }

        Closing += (_, e) =>
        {
            if (pendingRemote == 0)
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
            Psn.wpf_remote_cancel(pendingRemote);
        };
        Loaded += (_, _) => connectionTask = ConnectAsync(false);
        async Task ConnectAsync(bool resuming)
        {
            using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            attempt = current;
            var cancel = current.Token;
            resumingConnection = resuming;
            try
            {
                var target = resuming ? host with { Power = HostPower.Unknown } : host;
                var power =
                    remote == null
                        ? await LocalWake.PrepareAsync(
                            target,
                            credentials.RegKey,
                            text => viewModel.Status = text,
                            cancel,
                            () => PowerChangeSent?.Invoke()
                        )
                        : HostPower.Unknown;
                cancel.ThrowIfCancellationRequested();
                viewModel.Status = "正在连接…";
                var settings = videoSettings;
                if (hdr == null && !autoRegister && (disabledTracks & 2) == 0)
                {
                    hdr = new HdrSurface(settings.Codec == "h265_hdr", profile)
                    {
                        Width = Viewport.ActualWidth,
                        Height = Viewport.ActualHeight,
                        Focusable = false,
                    };
                    Viewport.Children.Add(hdr);
                    Viewport.UpdateLayout();
                }
                if (hdr != null && !hdr.Ready && settings.Codec == "h265_hdr")
                {
                    if (
                        Prompt.Show(
                            this,
                            "当前显示设备无法初始化 HDR。此次连接改用 SDR？",
                            "串流显示",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question
                        ) != MessageBoxResult.Yes
                    )
                    {
                        viewModel.Status = "已取消此次连接。";
                        return;
                    }
                    videoSettings = settings = settings with { Codec = "h265" };
                    Viewport.Children.Remove(hdr);
                    hdr.Dispose();
                    hdr = new HdrSurface(false, profile)
                    {
                        Width = Viewport.ActualWidth,
                        Height = Viewport.ActualHeight,
                        Focusable = false,
                    };
                    Viewport.Children.Add(hdr);
                    Viewport.UpdateLayout();
                }
                if (hdr != null && !hdr.Ready && settings.Codec != "h265_hdr")
                {
                    Viewport.Children.Remove(hdr);
                    hdr.Dispose();
                    hdr = null;
                }
                string outputDevice = profile.AudioOutputDevice;
                var account = new byte[8];
                if (remote != null)
                {
                    if (
                        !Convert.TryFromBase64String(
                            profile.Setting("psn_account_id", ""),
                            account,
                            out int size
                        )
                        || size != 8
                    )
                        throw new FormatException("PSN Account ID 无效，请重新登录。");
                    viewModel.Status = "正在通过 PSN 建立连接…";
                    string token = await PsnLogin.ConnectionToken(this, profile, resuming, cancel);
                    cancel.ThrowIfCancellationRequested();
                    if (token.Length == 0)
                    {
                        viewModel.Status = "已取消 PSN 登录。";
                        return;
                    }
                    if (Convert.ToBase64String(account) != profile.Setting("psn_account_id", ""))
                        throw new InvalidOperationException(
                            "PSN 账号已更换，请返回主机列表重新选择目标主机。"
                        );
                    pendingRemote = Psn.wpf_remote_new(
                        token,
                        SessionOptions.Flag(profile, "port_guessing_enabled", false) ? 1 : 0,
                        profile.Number("port_guessing_count", 75, 0, 75),
                        profile.Number("port_guessing_socket_count", 250, 0, 500)
                    );
                    if (pendingRemote == 0)
                        throw new InvalidOperationException("PSN 初始化失败。");
                    var connecting = pendingRemote;
                    string[] stages =
                    [
                        "正在探测网络…",
                        "正在创建 PSN 会话…",
                        "正在联系主机…",
                        "正在建立控制连接…",
                        "PSN 未能启动目标主机的远程游玩服务。",
                        "已联系 PSN，但当前网络无法连通主机。",
                    ];
                    int lastStage = 0;
                    int err = await Task.Run(() =>
                        Psn.wpf_remote_connect(connecting, remote.Uid, remote.Ps5 ? 1 : 0, stage =>
                        {
                            lastStage = stage;
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (
                                    pendingRemote == connecting
                                    && !cancelRequested
                                    && !cancel.IsCancellationRequested
                                )
                                    viewModel.Status = stages[stage];
                            });
                        })
                    );
                    if (cancelRequested)
                        return;
                    cancel.ThrowIfCancellationRequested();
                    if (err != 0 && lastStage >= 4)
                        throw new InvalidOperationException(stages[lastStage]);
                    Native.Check(err);
                }
                var transferred = pendingRemote;
                pendingRemote = 0; // wpf_stream_open consumes it even on failure.
                if (autoRegister)
                {
                    viewModel.Status = "正在通过 PSN 注册主机…";
                    var registration = await Task.Run(() =>
                    {
                        Native.Check(
                            Psn.wpf_remote_register(
                                transferred,
                                host.Ps5 ? 1 : 0,
                                account,
                                out var result
                            )
                        );
                        return result;
                    });
                    cancel.ThrowIfCancellationRequested();
                    string mac = Convert.ToHexString(registration.Mac);
                    if (
                        host.Mac.Length != 0
                        && !string.Equals(host.Mac, mac, StringComparison.OrdinalIgnoreCase)
                    )
                        throw new InvalidOperationException(
                            "PSN 返回的主机与选中的局域网主机不一致。"
                        );
                    if (!profile.Consoles([]).Any(h => h.Registered && h.Mac == mac))
                        profile.StoreRegistration("", registration, "");
                    viewModel.Status =
                        "已注册 "
                        + Native.CString(registration.Name)
                        + "。关闭此窗口后可从 PSN 远程连接。";
                    return;
                }
                var warmup = remote == null ? Stopwatch.StartNew() : null;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    startup =
                        warmup != null
                            ? new(TaskCreationOptions.RunContinuationsAsynchronously)
                            : null;
                    int generation = ++sessionGeneration;
                    callback = (kind, ptr) =>
                    {
                        string? detail = Marshal.PtrToStringUTF8(ptr);
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (generation == sessionGeneration)
                                Event(kind, detail);
                        });
                    };
                    storedPin = credentials.Pin;
                    sessionLog = new SessionLog(
                        SessionLog.Folder,
                        SessionOptions.Flag(profile, "log_sanitize", true)
                    );
                    Native.Check(
                        wpf_stream_open(
                            host.Address,
                            host.Ps5 ? 1 : 0,
                            credentials.RegKey,
                            credentials.Key,
                            Array.IndexOf(VideoSettings.Resolutions, settings.Resolution) + 1,
                            settings.FPS,
                            settings.Rate,
                            settings.Codec switch
                            {
                                "h265_hdr" => 2,
                                "h265" => 1,
                                _ => 0,
                            },
                            Volume.Value,
                            profile.Number("audio_buffer_size", 9600, 1920, 19200),
                            disabledTracks,
                            outputDevice,
                            softwareRecovery ? "none" : options.Decoder,
                            options.RequestIdr ? 1 : 0,
                            options.Loss,
                            softwareRecovery ? 0 : hdr?.DecodeDevice ?? 0,
                            SessionOptions.Flag(profile, "enable_speech_processing", false) ? 1 : 0,
                            profile.Number("noise_suppress_level", 6, 0, 60),
                            profile.Number("echo_suppress_level", 30, 0, 60),
                            transferred,
                            account,
                            callback,
                            sessionLog.Callback,
                            SessionOptions.Flag(profile, "log_verbose", false) ? 31 : 23,
                            out handle
                        )
                    );
                    wpf_pad_options(handle, padSettings.HapticGain, padSettings.RumbleGain);
                    padTimer.Start();
                    CompositionTarget.Rendering += Render;
                    Screen.Focus();
                    if (startup == null)
                        break;
                    string? transientError = await startup.Task.WaitAsync(cancel);
                    startup = null;
                    if (transientError == null)
                        break;
                    ReleaseSession();
                    if (
                        warmup!.Elapsed
                        >= TimeSpan.FromSeconds(power == HostPower.Unknown ? 35 : 20)
                    )
                    {
                        viewModel.Status = power switch
                        {
                            HostPower.Unknown =>
                                "手动地址未回应电源查询，发送唤醒后仍无法连接。请检查主机的待机联网、网络唤醒设置及地址是否仍然有效。",
                            HostPower.Standby => "主机已上线，但远程游玩服务尚未就绪。",
                            _ => "主机在线，但远程游玩服务未接受连接 · " + transientError,
                        };
                        break;
                    }
                    if (resuming && power == HostPower.Ready)
                    {
                        viewModel.Status = "正在等待主机释放上一次远程游玩会话…";
                    }
                    else if (power == HostPower.Unknown)
                    {
                        LocalWake.Send(host, credentials.RegKey);
                        PowerChangeSent?.Invoke();
                        viewModel.Status =
                            "主机未回应电源查询，已向配对地址发送唤醒，正在等待远程游玩服务…";
                    }
                    else
                    {
                        viewModel.Status =
                            power == HostPower.Standby
                                ? "主机已上线，正在等待远程游玩服务…"
                                : "正在重试本地串流连接…";
                    }
                    await Task.Delay(1000, cancel);
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // The stream window was closed while waiting for power or service readiness.
            }
            catch (Exception ex)
            {
                viewModel.Status = ex.Message;
            }
            finally
            {
                if (handle == 0)
                {
                    sessionLog?.Dispose();
                    sessionLog = null;
                }
                attempt = null;
                if (pendingRemote != 0)
                {
                    Psn.wpf_remote_free(pendingRemote);
                    pendingRemote = 0;
                }
                if (cancelRequested)
                    Close();
            }
        }
        LocationChanged += (_, _) => LossPopup.IsOpen = false;
        Deactivated += (_, _) =>
        {
            LossPopup.IsOpen = false;
            if (handle != 0 && !ended)
                wpf_input(handle, 0, 0);
        };
        Closed += (_, _) =>
        {
            ended = true;
            lifetime.Cancel();
            lifetime.Dispose();
            ReleaseSession();
            hdr?.Dispose();
            GC.KeepAlive(callback);
        };
    }

    private void ReleaseSession()
    {
        lossTimer.Stop();
        lossSamples.Clear();
        averageLoss = 0;
        LossPopup.IsOpen = false;
        firstFramePresented = false;
        renderFailures = 0;
        rebuiltSwapchain = false;
        previousTick = null;
        hdr?.ResetQueue();
        viewModel.UseAutomaticMenu();
        viewModel.UpdateMenu(true);
        padTimer.Stop();
        sessionGeneration++;
        if (loginDialog?.IsVisible == true)
            loginDialog.Close();
        SetRestricted(false);
        VideoDisabled.Visibility = Visibility.Collapsed;
        CompositionTarget.Rendering -= Render;
        if (handle != 0)
        {
            wpf_stream_close(handle);
            handle = 0;
        }
        sessionLog?.Dispose();
        sessionLog = null;
    }

    private void Event(int kind, string? detail)
    {
        if (ended || handle == 0)
            return;
        switch (kind)
        {
            case 12:
                viewModel.Status = "控制连接已建立，正在建立 PSN 数据连接…";
                break;
            case 13:
                viewModel.Status = "PSN 数据连接已建立，正在启动串流…";
                break;
            case 1:
                connected = true;
                lossTimer.Start();
                if ((disabledTracks & 2) != 0)
                {
                    viewModel.VideoNotice =
                        (disabledTracks == 3 ? "音频和视频已关闭。" : "视频已关闭。")
                        + "\n要恢复画面，请在主界面的“串流设置 → 串流内容”中选择“音频和视频”或“仅视频”，然后重新连接。";
                    VideoDisabled.Visibility = Visibility.Visible;
                }
                StreamConnected?.Invoke();
                if (
                    (disabledTracks & 2) == 0
                    && SessionOptions.Flag(streamProfile, "hide_cursor", true)
                )
                    Viewport.Cursor = Cursors.None;
                startup?.TrySetResult(null);
                viewModel.Status =
                    (disabledTracks & 2) == 0 && !firstFramePresented
                        ? WaitingForVideo
                        : ConnectedStatus;
                break;
            case 11:
                if (hdr != null)
                {
                    if (hdr.Queued)
                    {
                        if (hdr.Push(handle) < 0)
                            Presented(-1);
                    }
                    else if (!hdr.Sync)
                        Presented(hdr.Present(handle, (int)Mode, ZoomSlider.Value));
                }
                break;
            case 8:
                SetRestricted(true);
                break;
            case 9:
                SetRestricted(false);
                break;
            case 2:
                startup?.TrySetResult(null);
                if (loginDialog != null)
                    break;
                string pin = storedPin;
                storedPin = "";
                if (detail != null || pin.Length != 4 || !pin.All(char.IsAsciiDigit))
                {
                    viewModel.UseAutomaticMenu();
                    UpdateControls();
                    int generation = sessionGeneration;
                    loginDialog = new Form(
                        this,
                        detail == null ? "主机登录" : "PIN 有误，请重试",
                        "发送"
                    );
                    try
                    {
                        var input = loginDialog.Pin("4 位主机登录 PIN");
                        bool accepted = loginDialog.Accept();
                        if (generation != sessionGeneration || ended)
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
                if (handle != 0 && !ended)
                    Report(wpf_login(handle, pin));
                break;
            case 10:
                if (!resumingConnection)
                    goto case 3;
                goto case 5;
            case 5:
                if (startup?.TrySetResult(detail ?? "会话请求失败") == true)
                    break;
                goto case 3;
            case 14:
            case 3:
                startup?.TrySetResult(null);
                ended = true;
                Viewport.ClearValue(CursorProperty);
                viewModel.MicrophoneAvailable = false;
                ReleaseSession();
                viewModel.Status = EndMessage = "连接结束 · " + detail;
                if (kind == 14)
                    Close();
                else
                    _ = ReturnAfterError(lifetime.Token);
                break;
            case 7:
                viewModel.MicrophoneAvailable = true;
                if (!audioReady && (restoreMic ?? startMic))
                    SetMicrophone(true);
                restoreMic = null;
                audioReady = true;
                break;
            case 4:
                viewModel.Status = "音频设备 · " + detail;
                break;
            case 6:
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

    private void Presented(int result)
    {
        if (result > 0)
        {
            renderFailures = 0;
            rebuiltSwapchain = false;
            FramePresented();
        }
        else if (result < 0 && hdr != null && ++renderFailures >= 3)
        {
            renderFailures = 0;
            if (!rebuiltSwapchain && hdr.RebuildSwapchain())
                rebuiltSwapchain = true;
            else
                restartRenderer?.Invoke();
        }
    }

    private void SampleLoss(double loss)
    {
        if (lossSamples.Count == 11)
            lossSamples.Dequeue();
        lossSamples.Enqueue(loss);
        averageLoss = lossSamples.Average();
        UpdateLossWarning(averageLoss);
    }

    private void UpdateLossWarning(double loss)
    {
        if (
            lossWarning <= 0
            || loss <= lossWarning
            || !IsActive
            || WindowState == WindowState.Minimized
        )
        {
            LossPopup.IsOpen = false;
            return;
        }
        viewModel.PacketLoss = $"网络丢包 {loss:F1}%";
        LossPopup.HorizontalOffset = Math.Max(
            0,
            Viewport.ActualWidth - ((FrameworkElement)LossPopup.Child).Width - 12
        );
        LossPopup.IsOpen = true;
    }

    private void Render(object? sender, EventArgs args)
    {
        if (handle == 0 || ended)
            return;
        if (frameClock.Elapsed.TotalSeconds >= 1)
        {
            if (hdr?.DeviceLost == true)
            {
                restartRenderer?.Invoke();
                return;
            }
            string fps =
                $"{(framesPresented - lastSample) / frameClock.Elapsed.TotalSeconds:F1} fps";
            wpf_statistics(
                handle,
                out ulong lost,
                out ulong dropped,
                out int pending,
                out ulong age
            );
            string statistics = showStats
                ? $"{fps} · {wpf_bitrate(handle):F1} Mbps · 丢包 {averageLoss:F1}% · 丢失 {lost} 帧 · 覆盖 {dropped} 帧 · 等待 {pending} 帧 / {age} ms"
                : fps;
            if (showStats && hdr?.Ready == true)
            {
                if (hdr.Queued)
                    statistics += $" · 平均队列 {hdr.QueueDepthAverage:F1} 帧";
                var counts = hdr.Counts;
                statistics += $" · GPU 直读 {counts.Direct} / 上传 {counts.Upload}";
            }
            viewModel.Statistics = statistics;
            lastSample = framesPresented;
            frameClock.Restart();
        }
        if ((disabledTracks & 2) != 0)
            return;
        if (hdr != null)
        {
            if (
                (hdr.Queued || hdr.Sync)
                && args is RenderingEventArgs tick
                && previousTick != tick.RenderingTime
            )
            {
                double interval = previousTick is { } last
                    ? Math.Clamp((tick.RenderingTime - last).TotalSeconds, 0.001, 0.1)
                    : 1.0 / 60;
                previousTick = tick.RenderingTime;
                Presented(
                    hdr.Queued
                        ? hdr.PresentQueue((int)Mode, ZoomSlider.Value, interval)
                        : hdr.Present(handle, (int)Mode, ZoomSlider.Value)
                );
            }
            return;
        }
        var current = bitmap;
        current?.Lock();
        int result,
            width,
            height;
        try
        {
            result = wpf_frame(
                handle,
                current?.BackBuffer ?? 0,
                current?.PixelWidth ?? 0,
                current?.PixelHeight ?? 0,
                current?.BackBufferStride ?? 0,
                out width,
                out height
            );
            if (result == 1)
            {
                FramePresented();
                current!.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
        }
        finally
        {
            current?.Unlock();
        }
        if (result == 2 && width > 0 && height > 0)
        {
            bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            Screen.Source = bitmap;
            LayoutPicture();
        }
    }

    private void ConfigureDisplay(Profile profile, string windowType)
    {
        var culture = CultureInfo.InvariantCulture;
        bool valid = double.TryParse(
            profile.Setting("zoom_factor", "-1"),
            NumberStyles.Float,
            culture,
            out double value
        );
        ZoomSlider.Value = valid && double.IsFinite(value) ? Math.Clamp(value, -1, 4) : -1;
        ModeBox.SelectedIndex = (int)(
            windowType switch
            {
                "Zoom" => PictureMode.Zoom,
                "Stretch" => PictureMode.Stretch,
                _ => PictureMode.Fit,
            }
        );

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
        Viewport.SizeChanged += (_, _) => LayoutPicture();
        Viewport.MouseLeftButtonDown += (_, _) => Screen.Focus();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(LayoutPicture);
        DisplayChanged();
        if (windowType is "Fullscreen" or "Zoom" or "Stretch")
            ToggleFullscreen();
    }

    private void LayoutPicture()
    {
        if (hdr != null)
        {
            hdr.Width = Viewport.ActualWidth;
            hdr.Height = Viewport.ActualHeight;
            return;
        }
        if (Screen.Source is not BitmapSource frame)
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
            double sourceWidth = frame.PixelWidth / dpi.DpiScaleX;
            double sourceHeight = frame.PixelHeight / dpi.DpiScaleY;
            double scale =
                Mode == PictureMode.Fit ? Math.Min(width / sourceWidth, height / sourceHeight)
                : ZoomSlider.Value == -1 ? Math.Max(width / sourceWidth, height / sourceHeight)
                : Math.Pow(2, ZoomSlider.Value);
            pictureWidth = sourceWidth * scale;
            pictureHeight = sourceHeight * scale;
        }
        Screen.Width = pictureWidth;
        Screen.Height = pictureHeight;
        Canvas.SetLeft(Screen, (width - pictureWidth) / 2);
        Canvas.SetTop(Screen, (height - pictureHeight) / 2);
    }

    private void Report(int error)
    {
        try
        {
            Native.Check(error);
        }
        catch (Exception ex)
        {
            viewModel.Status = ex.Message;
        }
    }

    private void SetMicrophone(bool enable)
    {
        if (ended || handle == 0)
            return;
        int error = wpf_microphone(handle, enable ? 1 : 0, micDevice);
        if (error != 0)
            Report(error);
        if (!enable || error == 0)
            viewModel.MicrophoneOn = enable;
    }

    private void SyncPresetMenu()
    {
        string current = streamProfile.Setting("placebo_preset", "high_quality");
        foreach (MenuItem item in PresetMenu.Items)
            item.IsChecked = (string)item.Tag == current;
    }

    private void RenderSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            RenderSettings.Edit(this, streamProfile);
            hdr?.ApplySettings();
            SyncPresetMenu();
        }
        catch (Exception ex)
        {
            viewModel.Status = ex.Message;
        }
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        SetMicrophone(!viewModel.MicrophoneOn);
        Screen.Focus();
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (handle != 0 && !ended)
            Report(wpf_home(handle));
        if (Restricted.IsVisible)
            RestrictedHome.Focus();
        else
            Screen.Focus();
    }

    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        if (
            handle != 0
            && !ended
            && Prompt.Show(this, "让主机进入待机模式？", "主机待机", MessageBoxButton.YesNo)
                == MessageBoxResult.Yes
        )
        {
            int error = RequestSleep();
            sleepRequested = error == 0;
            Report(error);
        }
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
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = previousWindowState;
            MaxWidth = windowLimit.Width;
            MaxHeight = windowLimit.Height;
        }
        else
        {
            previousWindowState = WindowState;
            MaxWidth = MaxHeight = double.PositiveInfinity;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        UpdateControls();
    }
}
