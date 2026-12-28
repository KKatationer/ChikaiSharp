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

    private LanStream? lan;
    private LocalControl? localControl;
    private LocalSession? localSession;
    private int sessionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? attempt;
    private TaskCompletionSource<string?>? startup;
    private Task connectionTask = Task.CompletedTask;
    private int powerGeneration;
    private bool suspended;
    private bool exitConfirmed;
    private bool sleepRequested;
    private bool waitForRelease;
    private bool connected;
    private bool ended;
    private bool cancelRequested;
    private string storedPin;
    private Form? loginDialog;
    private bool loginCancelled;

    private PsnSession? pendingRemote;
    private PsnSession? psnSession;
    private Task remoteStopped = Task.CompletedTask;

    private VideoPacketReceiver? videoPackets;
    private VideoSurface? windowsSurface;
    private WindowsVideoSession? windowsVideo;
    private Task videoStopped = Task.CompletedTask;
    private uint videoWidth;
    private uint videoHeight;
    private long framesPresented;
    private bool firstFramePresented;
    private long nextControlsCheck;
    private long lastSample;

    private WindowsAudio? audio;
    private AudioUnits? soundUnits;
    private AudioUnits? hapticUnits;
    private MicrophonePackets? microphonePackets;
    private bool? restoreMic;
    private bool audioReady;
    private int deviceFailures;

    private readonly DispatcherTimer padTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(8),
    };

    private readonly Stopwatch frameClock = Stopwatch.StartNew();
    private WindowsPad? pad;
    private readonly int?[] contacts = new int?[2];
    private readonly bool[] contactClicks = new bool[2];
    private bool mouseClick;
    private long lastTap = -1000;

    private PictureMode Mode => (PictureMode)ModeBox.SelectedIndex;
    private bool HasSession => lan != null;
    private double Bitrate => lan?.Bitrate ?? 0;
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

    internal Task Stopped => Task.WhenAll(videoStopped, remoteStopped);

    internal bool Released =>
        !HasSession
        && videoPackets == null
        && localControl == null
        && localSession == null
        && windowsVideo == null
        && windowsSurface == null
        && audio == null
        && pad == null
        && psnSession == null
        && pendingRemote == null;

    internal bool Canceled => cancelRequested;
    internal LocalControl? ControlChannel => localControl;
    internal LocalSession? Session => localSession;
    internal VideoPacketReceiver? Receiver => videoPackets;
    internal WindowsAudio? Audio => audio;
    internal int DeviceFailures => deviceFailures;
    internal bool RemoteReady => psnSession?.DataReady == true;
    internal WindowsCodec? Codec => windowsVideo?.Codec;
    internal (uint Width, uint Height) Resolution => (videoWidth, videoHeight);
    internal ulong Lost => lan?.Lost ?? 0;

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
            if (HasSession && localControl != null)
                SampleLoss(100 * localControl.Datagrams.Stats.LastLoss);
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
        storedPin = credentials.Pin;

        SourceInitialized += (_, _) =>
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(PowerMessage);
        PreviewKeyDown += HandleShortcut;
        Closing += HandleClosing;
        Loaded += (_, _) => connectionTask = ConnectAsync(false);
        LocationChanged += (_, _) => LossPopup.IsOpen = false;
        Deactivated += (_, _) =>
        {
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
                audio?.Volume(Volume.Value / 128f);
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
        if (message != powerBroadcast || autoRegister || ended)
            return 0;
        if (code == suspend && (connected || !connectionTask.IsCompleted || suspended))
        {
            if (audioReady)
                restoreMic = viewModel.MicrophoneOn;
            suspended = true;
            powerGeneration++;
            attempt?.Cancel();
            if (
                HasSession
                && connected
                && streamProfile.Setting("suspend_action", "nothing") == "sleep"
            )
                RequestSleep();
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

        bool canSleep = connected && !ended && HasSession && !loginCancelled;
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

        int error = lan?.Command(LanControl.UiCommand.Standby) ?? -1;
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
        if (pendingRemote == null)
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
        bool hadSession = connected || HasSession;
        ended = true;
        lifetime.Cancel();
        lifetime.Dispose();
        ReleaseSession();
        if (hadSession)
            lastClose = (host.Mac, Stopwatch.GetTimestamp(), Stopped);
    }

    private void WaitingForRelease()
    {
        waitForRelease = true;
        viewModel.Status = "正在等待主机释放上一次远程游玩会话…";
    }

    private async Task<HostPower> PrepareHostAsync(bool resuming, CancellationToken cancel)
    {
        if (lastClose is { } recent
            && recent.Mac.Equals(host.Mac, StringComparison.OrdinalIgnoreCase)
            && (!recent.Stopped.IsCompleted
                || Stopwatch.GetElapsedTime(recent.Timestamp) < TimeSpan.FromSeconds(20)))
        {
            WaitingForRelease();
            await recent.Stopped.WaitAsync(TimeSpan.FromSeconds(20), cancel);
            var remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(recent.Timestamp);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, cancel);
        }
        if (remote != null)
            return HostPower.Unknown;

        var target = resuming ? host with
        {
            Power = HostPower.Unknown
        } : host;
        return await LocalWake.PrepareAsync(
            target,
            credentials.RegKey,
            text => viewModel.Status = text,
            cancel,
            () => PowerChangeSent?.Invoke());
    }

    private async Task ConnectRemoteAsync(RemoteConsole device, string outputDevice, bool resuming, CancellationToken cancel)
    {
        var profile = streamProfile;
        var account = new byte[8];
        await remoteStopped.WaitAsync(cancel);
        if (
            !Convert.TryFromBase64String(profile.Setting("psn_account_id", ""), account, out int size)
            || size != 8
        )
            throw new FormatException("PSN Account ID 无效，请重新登录。");
        viewModel.Status = "正在通过 PSN 建立连接…";
        string token = passive
            ? profile.Setting("psn_auth_token", "")
            : await PsnLogin.ConnectionToken(this, profile, resuming, cancel);
        cancel.ThrowIfCancellationRequested();
        if (token.Length == 0)
        {
            viewModel.Status = "已取消 PSN 登录。";
            return;
        }
        if (Convert.ToBase64String(account) != profile.Setting("psn_account_id", ""))
            throw new InvalidOperationException("PSN 账号已更换，请返回主机列表重新选择目标主机。");
        int bindings = udpBindings ?? Psn.BindingCount(profile);
        pendingRemote = new PsnSession(token, bindings);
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
        void Progress(int stage)
        {
            if ((uint)stage >= stages.Length)
                throw new InvalidOperationException("PSN 连接阶段无效。");
            Dispatcher.BeginInvoke(() =>
            {
                if (
                    pendingRemote == connecting
                    && !cancelRequested
                    && !cancel.IsCancellationRequested
                )
                {
                    viewModel.Status = stages[stage];
                    ConnectionStage?.Invoke(stage);
                }
            });
        }
        var registration = await connecting.ConnectAsync(
            device.Uid,
            host.Ps5,
            account,
            host.Mac,
            Progress,
            cancel);
        cancel.ThrowIfCancellationRequested();
        if (Convert.ToBase64String(account) != profile.Setting("psn_account_id", ""))
            throw new InvalidOperationException("PSN 账号已更换，请重新选择主机。");
        if (autoRegister)
        {
            string mac = Convert.ToHexString(registration.Mac);
            if (!profile.Consoles([]).Any(h => h.Registered && h.Mac == mac))
                profile.StoreRegistration("", registration);
            viewModel.Status =
                "已注册 "
                + registration.Name
                + "。关闭此窗口后可从 PSN 远程连接。";
            return;
        }
        // Remote registration keys are scoped to this session. Never overwrite the LAN pair.
        viewModel.Status = "正在协商 PSN 远程会话…";
        var request = await connecting.OpenAsync(registration.RegKey, cancel, WaitingForRelease);
        cancel.ThrowIfCancellationRequested();
        startup = null;
        await StartSessionAsync(request, registration.RegKey, registration.Key, outputDevice, cancel);
    }

    private async Task ConnectLocalAsync(HostPower power, string outputDevice, CancellationToken cancel)
    {
        var warmup = Stopwatch.StartNew();

        async Task<bool> RetryAsync(string transientError)
        {
            cancel.ThrowIfCancellationRequested();
            if (
                warmup.Elapsed
                >= TimeSpan.FromSeconds(power == HostPower.Unknown ? 35 : 20)
            )
            {
                viewModel.Status = power switch
                {
                    HostPower.Unknown => "手动地址未回应电源查询，发送唤醒后仍无法连接。请检查主机的待机联网、网络唔醒设置及地址是否仍然有效。",
                    HostPower.Standby => "主机已上线，但远程游玩服务尚未就绪。",
                    _ => "主机在线，但远程游玩服务未接受连接 · " + transientError,
                };
                return false;
            }
            if (waitForRelease && power == HostPower.Ready)
                WaitingForRelease();
            else if (power == HostPower.Unknown)
            {
                LocalWake.Send(host, credentials.RegKey);
                PowerChangeSent?.Invoke();
                viewModel.Status = "主机未回应电源查询，已向配对地址发送唤醒，正在等待远程游玩服务…";
            }
            else
                viewModel.Status = power == HostPower.Standby
                    ? "主机已上线，正在等待远程游玩服务…"
                    : "正在重试本地串流连接…";
            await Task.Delay(1000, cancel);
            return true;
        }
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            LocalSessionRequest local;
            try
            {
                local = await LocalSessionRequest.OpenWhenAvailableAsync(
                    host.Address,
                    host.Ps5,
                    credentials.RegKey,
                    cancel,
                    WaitingForRelease);
                cancel.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
                when (ex
                        is System.Net.Sockets.SocketException
                            or System.IO.IOException
                            or TimeoutException
                )
            {
                if (!await RetryAsync(ex.Message))
                    break;
                continue;
            }
            startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await StartSessionAsync(local, credentials.RegKey, credentials.Key, outputDevice, cancel);
            string? transientError = await startup.Task.WaitAsync(cancel);
            startup = null;
            if (transientError == null)
                break;
            ReleaseSession();
            if (!await RetryAsync(transientError))
                break;
        }
    }

    private async Task StartSessionAsync(LocalSessionRequest local, byte[] regKey, byte[] sessionKey, string outputDevice, CancellationToken cancel)
    {
        var settings = videoSettings;
        int generation = ++sessionGeneration;
        if (!autoRegister && (disabledTracks & 2) == 0)
        {
            await videoStopped;
            cancel.ThrowIfCancellationRequested();
            StartWindowsVideo(
                generation,
                settings.FPS,
                SessionOptions.Flag(streamProfile, "vsync", false));
        }
        storedPin = credentials.Pin;
        videoPackets = new VideoPacketReceiver();
        localControl = new LocalControl(local.Address)
        {
            PromptPin = retry =>
                Dispatcher.BeginInvoke(() =>
                {
                    if (generation == sessionGeneration)
                        HandleSessionEvent(2, retry ? "incorrect" : null);
                }),
        };
        StartDevices(generation, outputDevice);
        int codec = settings.Codec switch
        {
            "h265_hdr" => 2,
            "h265" => 1,
            _ => 0,
        };
        int resolution =
            Array.IndexOf(VideoSettings.Resolutions, settings.Resolution) + 1;
        void Notify(int kind, string? detail) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (generation != sessionGeneration)
                    return;
                if (kind == 3 && waitForRelease && !connected && startup != null)
                    kind = 5;
                HandleSessionEvent(kind, detail);
            });
        pendingRemote?.Attach(localControl);
        var ctrl = new LanControl(localControl, local.Target, local.Nonce, regKey, sessionKey, Notify)
        {
            Codec = codec,
        };
        lan = new LanStream(
            localControl,
            ctrl,
            host.Ps5,
            resolution,
            settings.FPS,
            settings.Rate,
            options.RequestIdr,
            videoPackets,
            windowsVideo?.Callback,
            ManagedDevice,
            Notify,
            pendingRemote);
        psnSession = pendingRemote;
        pendingRemote = null;
        localSession = new LocalSession(lan.Invoke, localControl, host.Ps5, options.Loss);
        if (!passive)
            padTimer.Start();
        CompositionTarget.Rendering += Render;
        Screen.Focus();
    }

    private void StartDevices(int generation, string outputDevice)
    {
        void DeviceError(string message)
        {
            if (Interlocked.Increment(ref deviceFailures) != 1)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                if (generation == sessionGeneration)
                    viewModel.Status = "音频或手柄 · " + message;
            });
        }

        deviceFailures = 0;
        microphonePackets = new MicrophonePackets(
            host.Ps5,
            (packet, length) => lan?.Microphone(packet, length) ?? -1);
        if (!passive)
        {
            pad = new WindowsPad(host.Ps5, DeviceError);
            pad.Gains(padSettings.HapticGain, padSettings.RumbleGain);
        }

        audio = new WindowsAudio(
            passive ? "" : outputDevice,
            streamProfile.Number("audio_buffer_size", 9600, 1920, 19200),
            SessionOptions.Flag(streamProfile, "enable_speech_processing", false),
            streamProfile.Number("noise_suppress_level", 6, 0, 60),
            streamProfile.Number("echo_suppress_level", 30, 0, 60),
            microphonePackets.Push,
            DeviceError);
        audio.Volume(passive ? 0 : Volume.Value / 128f);
        soundUnits = new AudioUnits(false, audio.Packet);
        hapticUnits = new AudioUnits(true, unit => pad?.Event(3, unit));
    }

    private async Task ConnectAsync(bool resuming)
    {
        using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        attempt = current;
        var cancel = current.Token;
        waitForRelease = resuming;
        try
        {
            var power = await PrepareHostAsync(resuming, cancel);
            cancel.ThrowIfCancellationRequested();
            viewModel.Status = "正在连接…";
            string outputDevice = streamProfile.AudioOutputDevice;
            if (remote == null)
                await ConnectLocalAsync(power, outputDevice, cancel);
            else
                await ConnectRemoteAsync(remote, outputDevice, resuming, cancel);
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
                ReleaseSession();
            if (passive)
                _ = Dispatcher.BeginInvoke(Close);
            viewModel.Status =
                remote == null ? ex.Message
                : ex is TimeoutException or OperationCanceledException ? "PSN 连接超时。"
                : $"PSN 连接失败 · {ex.GetType().Name}";
        }
        finally
        {
            if (!HasSession)
            {
                audio?.Dispose();
                audio = null;
                pad?.Dispose();
                pad = null;
                localControl?.Dispose();
                localControl = null;
                StopWindowsVideo();
                videoPackets = null;
            }
            attempt = null;
            if (pendingRemote != null)
            {
                await pendingRemote.DisposeAsync();
                pendingRemote = null;
            }
            if (cancelRequested)
                Close();
        }
    }

    private void FramePresented()
    {
        framesPresented++;
        PresentationCompleted?.Invoke();
        if (firstFramePresented)
            return;
        firstFramePresented = true;
        if (viewModel.Status == WaitingForVideo)
            viewModel.Status = ConnectedStatus;
    }

    private void StartWindowsVideo(int generation, int fps, bool sync)
    {
        windowsSurface = new VideoSurface
        {
            Width = Math.Max(1, Viewport.ActualWidth),
            Height = Math.Max(1, Viewport.ActualHeight),
            Focusable = false,
        };
        Viewport.Children.Add(windowsSurface);
        Viewport.UpdateLayout();
        void Post(Action action) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (!ended && generation == sessionGeneration && windowsVideo != null)
                    action();
            });

        windowsVideo = new WindowsVideoSession(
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
            message => Post(() => HandleSessionEvent(3, message)));
    }

    private void StopWindowsVideo()
    {
        if (windowsSurface == null)
            return;
        var surface = windowsSurface;
        var video = windowsVideo;
        windowsSurface = null;
        windowsVideo = null;
        videoWidth = videoHeight = 0;
        surface.Visibility = Visibility.Collapsed;
        videoStopped = ReleaseAsync();

        async Task ReleaseAsync()
        {
            try
            {
                if (video != null)
                    await video.StopAsync();
            }
            finally
            {
                Viewport.Children.Remove(surface);
                surface.Dispose();
            }
        }
    }

    private void ReleaseSession()
    {
        sleepRequested = false;
        lossTimer.Stop();
        lossSamples.Clear();
        averageLoss = 0;
        LossPopup.IsOpen = false;
        firstFramePresented = false;
        viewModel.UseAutomaticMenu();
        viewModel.UpdateMenu(true);
        padTimer.Stop();
        sessionGeneration++;
        if (loginDialog?.IsVisible == true)
            loginDialog.Close();
        SetRestricted(false);
        VideoDisabled.Visibility = Visibility.Collapsed;
        CompositionTarget.Rendering -= Render;
        audio?.Microphone(false, null);
        microphonePackets?.ClearHistory();
        microphonePackets = null;
        localSession?.Dispose();
        localSession = null;
        lan?.Dispose();
        lan = null;
        soundUnits = hapticUnits = null;
        audio?.Dispose();
        audio = null;
        pad?.Dispose();
        pad = null;
        localControl?.Dispose();
        localControl = null;
        if (psnSession != null)
        {
            remoteStopped = psnSession.DisposeAsync().AsTask();
            psnSession = null;
        }
        videoPackets = null;
        StopWindowsVideo();
    }

    private void HandleSessionEvent(int kind, string? detail)
    {
        if (ended || !HasSession)
            return;
        if (passive && kind == 2)
        {
            Close();
            return;
        }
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
                    loginDialog = new Form(this, detail == null ? "主机登录" : "PIN 有误，请重试", "发送");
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
                if (HasSession && !ended)
                    Report(lan?.Command(
                        LanControl.UiCommand.LoginPin,
                        System.Text.Encoding.ASCII.GetBytes(pin)) ?? -1);
                break;

            case 10:
                if (!waitForRelease)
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
            Viewport.ActualWidth - ((FrameworkElement)LossPopup.Child).Width - 12);
        LossPopup.IsOpen = true;
    }

    private void Render(object? sender, EventArgs args)
    {
        if (!HasSession || ended)
            return;
        if (frameClock.Elapsed.TotalSeconds >= 1)
        {
            string fps =
                $"{(framesPresented - lastSample) / frameClock.Elapsed.TotalSeconds:F1} fps";
            viewModel.Statistics =
                showStats && windowsVideo != null
                    ? $"{fps} · Windows {windowsVideo.CodecName} · {Bitrate:F1} Mbps · 丢包 {averageLoss:F1}%"
                        + $" · 丢失 {Lost} 帧 · 解码队列 {windowsVideo.Pending} 帧"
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
        Viewport.SizeChanged += (_, _) => LayoutPicture();
        Viewport.MouseLeftButtonDown += (_, _) => Screen.Focus();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(LayoutPicture);
        DisplayChanged();
    }

    private void LayoutPicture()
    {
        if (windowsSurface == null || windowsVideo == null)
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
        windowsVideo.SetCrop(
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

    private void ConfigureSound(int channels, int rate)
    {
        soundUnits?.Reset();
        hapticUnits?.Reset();
        if ((disabledTracks & 1) == 0)
            audio?.Format(channels, rate);
    }

    private void ManagedDevice(int kind, ReadOnlySpan<byte> bytes, int value)
    {
        if (kind == 1)
        {
            ConfigureSound(bytes[0], value);
            return;
        }
        if (kind == 2)
        {
            if ((disabledTracks & 1) == 0)
                soundUnits?.Receive(bytes, value);
        }
        else if (kind == 3)
            hapticUnits?.Receive(bytes, value);
        else
            pad?.Event(kind, bytes);
    }

    private void SetMicrophone(bool enable)
    {
        if (ended || !HasSession || audio == null)
            return;
        if (!enable)
        {
            audio.Microphone(false, null);
            microphonePackets?.ClearHistory();
        }
        int error = lan?.Command(enable ? LanControl.UiCommand.UnmuteMic : LanControl.UiCommand.MuteMic) ?? -1;
        if (error != 0)
            Report(error);
        bool active = enable && error == 0 && audio.Microphone(true, micDevice);
        if (enable && error == 0 && !active)
            Report(lan?.Command(LanControl.UiCommand.MuteMic) ?? -1);
        viewModel.MicrophoneOn = active;
        pad?.Muted(!active);
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        SetMicrophone(!viewModel.MicrophoneOn);
        Screen.Focus();
    }

    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (HasSession && !ended)
            Report(lan?.Command(LanControl.UiCommand.Home) ?? -1);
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
        if (pad == null)
            return;
        var state = pad.Poll(TouchpadPressed, focus, out bool toggleMic);
        if (localControl != null)
        {
            var udp = localControl.Datagrams;
            if (udp.Feedback?.Update(state) == true)
                udp.Changed.Set();
        }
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
            pad?.Pointer(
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