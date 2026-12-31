using ChikaiSharp.Services;

namespace ChikaiSharp.ViewModels;

internal sealed class StreamWindowViewModel : ObservableObject
{
    internal bool? MenuOverride
    {
        get; private set;
    }
    public RelayCommand ToggleMenuCommand
    {
        get;
    }

    public bool MenuVisible
    {
        get;
        private set => SetProperty(ref field, value);
    } = true;

    private enum Phase { Connecting, WaitingForVideo, Playing, Stopped }

    private Phase phase;
    private string message = "正在连接…";
    private string? deviceWarning;
    private string connectedMessage = "已连接";

    public bool Connecting => phase is Phase.Connecting or Phase.WaitingForVideo;
    public string Status => deviceWarning == null || phase == Phase.Stopped
        ? message : $"{message} · {deviceWarning}";
    internal bool KeepMenuVisible => phase != Phase.Playing || deviceWarning != null;

    private void Update(Phase next, string text)
    {
        phase = next;
        message = text;
        Notify(nameof(Status));
        Notify(nameof(Connecting));
    }

    internal void BeginConnection()
    {
        deviceWarning = null;
        Update(Phase.Connecting, "正在连接…");
    }

    internal void Progress(string text) => Update(Phase.Connecting, text);

    internal void Connected(int disabledTracks, bool framePresented)
    {
        connectedMessage = disabledTracks switch
        {
            1 => "已连接 · 音频已关闭",
            2 => "已连接 · 视频已关闭",
            3 => "已连接 · 音频和视频已关闭",
            _ => "已连接",
        };
        if ((disabledTracks & 2) == 0 && !framePresented)
            Update(Phase.WaitingForVideo, "已连接 · 正在等待第一帧画面…");
        else
            Update(Phase.Playing, connectedMessage);
    }

    internal void FirstFrame()
    {
        if (phase == Phase.WaitingForVideo)
            Update(Phase.Playing, connectedMessage);
    }

    internal void Warn(string warning)
    {
        deviceWarning = warning;
        Notify(nameof(Status));
    }

    internal void Stop(string? text = null) => Update(Phase.Stopped, text ?? message);

    public string Statistics
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public string PacketLoss
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public string ZoomLabel
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public string VideoNotice
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public bool MicrophoneAvailable
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool MicrophoneOn
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                Notify(nameof(MicrophoneLabel));
        }
    }

    public string MicrophoneLabel => MicrophoneOn ? "静音麦克风" : "开启麦克风";

    internal StreamWindowViewModel(Action<bool> focusMenuOrScreen)
    {
        ToggleMenuCommand = new RelayCommand(() =>
        {
            MenuVisible = !MenuVisible;
            MenuOverride = MenuVisible;
            focusMenuOrScreen(MenuVisible);
        });
    }

    internal void UseAutomaticMenu()
    {
        MenuOverride = null;
    }

    internal void UpdateMenu(bool visible)
    {
        MenuVisible = MenuOverride ?? visible;
    }
}
