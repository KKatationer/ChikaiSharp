using ChikaiSharp.Models;
using ChikaiSharp.Services;

namespace ChikaiSharp.ViewModels;

internal sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly Dictionary<string, long> powerChanges = [];
    private CancellationTokenSource remoteLifetime = new();

    internal Profile Profile { get; private set; }
    internal List<FoundHost> Discovered { get; set; } = [];
    internal List<RemoteConsole> RemoteDevices { get; set; } = [];
    internal Task<List<RemoteConsole>>? RemoteQuery { get; private set; }

    public RelayCommand ConnectCommand { get; }
    public RelayCommand PairCommand { get; }
    public RelayCommand WakeCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ForgetCommand { get; }
    public RelayCommand PinCommand { get; }

    public IReadOnlyList<ConsoleEntry> Hosts { get; private set; } = [];
    public bool IsEmpty => Hosts.Count == 0;
    public string ProfileName => "配置 · " + (Profile.Name.Length > 0 ? Profile.Name : "默认");

    public string Status
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public bool DiscoveryEnabled
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool CoreReady
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                UpdateActions();
        }
    }

    public bool IsPairing
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                UpdateActions();
        }
    }

    public ConsoleEntry? SelectedHost
    {
        get;
        set
        {
            if (ReferenceEquals(field, value))
                return;

            field = value;
            Notify();
            UpdateActions();
        }
    }

    public bool CanChangeProfile => !IsPairing;
    public bool CanPair => CoreReady && !IsPairing;
    public string ConnectLabel => SelectedHost is { Registered: false } ? "配对…" : "连接";
    public string DeleteLabel => SelectedHost?.CanHide == true ? "隐藏主机" : "删除手动地址";

    internal MainWindowViewModel(
        Profile profile,
        Action connect,
        Action pair,
        Action delete,
        Action forget,
        Action editPin
    )
    {
        Profile = profile;
        PairCommand = new RelayCommand(pair, () => CanPair);
        ConnectCommand = new RelayCommand(
            () =>
            {
                if (SelectedHost is { Registered: true })
                    connect();
                else
                    pair();
            },
            () => CanPair && SelectedHost != null
        );
        WakeCommand = new RelayCommand(
            Wake,
            () => CoreReady && SelectedHost is { Registered: true, Address.Length: > 0 }
        );
        DeleteCommand = new RelayCommand(delete, () => SelectedHost?.CanHide == true || SelectedHost?.ManualIndex > 0);
        ForgetCommand = new RelayCommand(forget, () => !IsPairing && SelectedHost?.Registered == true);
        PinCommand = new RelayCommand(editPin, () => SelectedHost?.Registered == true);
    }

    private void UpdateActions()
    {
        Notify(nameof(ConnectLabel));
        Notify(nameof(DeleteLabel));
        Notify(nameof(CanChangeProfile));
        Notify(nameof(CanPair));
        PairCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
        WakeCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ForgetCommand.NotifyCanExecuteChanged();
        PinCommand.NotifyCanExecuteChanged();
    }

    internal void Reload()
    {
        var items = Profile.Consoles(Discovered);
        Psn.AddRemoteEntries(items, RemoteDevices, powerChanges.Keys);
        var prior = SelectedHost;
        var selection = items.Find(h => h.Mac == prior?.Mac && h.Address == prior?.Address)
            ?? items.Find(h => h.Mac.Length != 0 && h.Mac == prior?.Mac)
            ?? items.FirstOrDefault();

        Hosts = items;
        Notify(nameof(Hosts));
        SelectedHost = selection;
        Notify(nameof(IsEmpty));
    }

    internal void ChangeProfile(Profile next)
    {
        ResetRemoteHosts();
        powerChanges.Clear();
        Profile = next;
        Notify(nameof(ProfileName));
    }

    private void Wake()
    {
        if (SelectedHost is not { } host)
            return;

        try
        {
            ConsoleDiscovery.Wake(host.Address, Profile.Credential(host.Mac), host.Ps5);
            _ = TrackPowerChange(host.Mac);
            Status = "已发送唤醒请求。";
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
    }

    internal async Task TrackPowerChange(string mac)
    {
        if (mac.Length == 0)
            return;
        long deadline = Environment.TickCount64 + 10000;
        bool first = powerChanges.TryAdd(mac, deadline);
        powerChanges[mac] = deadline;
        if (first)
            Reload();
        await Task.Delay(TimeSpan.FromSeconds(10));
        if (powerChanges.TryGetValue(mac, out var current) && current == deadline)
        {
            powerChanges.Remove(mac);
            Reload();
        }
    }

    internal bool HasPsnCredentials() =>
        Profile.Setting("psn_auth_token", "").Length != 0
        || Profile.Setting("psn_refresh_token", "").Length != 0;

    internal void ResetRemoteHosts()
    {
        remoteLifetime.Cancel();
        remoteLifetime.Dispose();
        remoteLifetime = new();
        RemoteQuery = null;
        RemoteDevices = [];
    }

    internal Task<List<RemoteConsole>> QueryRemoteHosts()
    {
        if (!HasPsnCredentials())
            return Task.FromResult(new List<RemoteConsole>());
        if (RemoteQuery is { IsCompleted: false })
            return RemoteQuery;
        if (RemoteQuery is { IsCompletedSuccessfully: true })
            return Task.FromResult(RemoteDevices);
        return RemoteQuery = LoadRemoteHosts(Profile, remoteLifetime.Token);
    }

    private async Task<List<RemoteConsole>> LoadRemoteHosts(
        Profile source,
        CancellationToken cancel
    )
    {
        string token = await PsnLogin.AccessToken(source, cancel);
        cancel.ThrowIfCancellationRequested();
        var devices =
            token.Length == 0 ? [] : await Psn.DevicesAsync(token, false, cancel);
        cancel.ThrowIfCancellationRequested();
        RemoteDevices = devices;
        Reload();
        return devices;
    }

    internal async Task RefreshRemoteHosts()
    {
        try
        {
            await QueryRemoteHosts();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("PSN 主机列表刷新失败 · " + ex.Message);
        }
    }

    internal async Task RefreshPsn()
    {
        if (!HasPsnCredentials())
            return;
        var cancel = remoteLifetime.Token;
        if (RemoteQuery?.IsCompleted != false)
            RemoteQuery = null;
        try
        {
            await QueryRemoteHosts();
            if (!cancel.IsCancellationRequested)
                Status = "PSN 主机列表已刷新。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cancel.IsCancellationRequested)
                Status = "PSN 刷新失败 · " + ex.Message;
        }
    }

    public void Dispose()
    {
        powerChanges.Clear();
        remoteLifetime.Cancel();
        remoteLifetime.Dispose();
    }
}
