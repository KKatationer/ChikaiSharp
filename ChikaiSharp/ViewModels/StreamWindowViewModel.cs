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

    public bool Connecting
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public string Status
    {
        get;
        set => SetProperty(ref field, value);
    } = "正在连接…";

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
