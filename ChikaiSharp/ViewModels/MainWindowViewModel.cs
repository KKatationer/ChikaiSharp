using ChikaiSharp.Models;
using ChikaiSharp.Services;

namespace ChikaiSharp.ViewModels;

internal sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private CancellationTokenSource remoteLifetime = new CancellationTokenSource();

    internal Profile Profile
    {
        get;
    }
    internal List<FoundHost> Discovered { get; set; } = [];
    internal List<RemoteConsole> RemoteDevices { get; set; } = [];
    internal Task<List<RemoteConsole>>? RemoteQuery
    {
        get; private set;
    }

    public RelayCommand ConnectCommand
    {
        get;
    }
    public RelayCommand PairCommand
    {
        get;
    }

    public IReadOnlyList<ConsoleEntry> Hosts { get; private set; } = [];
    public bool IsEmpty => Hosts.Count == 0;

    public bool PsnSignedIn { get; private set; }
    public bool PsnExpired { get; private set; }

    internal void UpdatePsnAccount(bool expired = false)
    {
        PsnSignedIn = !expired && HasPsnCredentials();
        PsnExpired = expired;
        Notify(nameof(PsnSignedIn));
        Notify(nameof(PsnExpired));
    }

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

    public bool CanOpenSettings => !IsPairing;
    public bool CanPair => CoreReady && !IsPairing;

    internal MainWindowViewModel(Profile profile, Action connect, Action pair)
    {
        Profile = profile;
        PairCommand = new RelayCommand(pair, () => CanPair);
        ConnectCommand = new RelayCommand(() =>
        {
            if (SelectedHost is { Registered: true })
                connect();
            else
                pair();
        }, () => CanPair && SelectedHost != null);
    }

    private void UpdateActions()
    {
        Notify(nameof(CanOpenSettings));
        Notify(nameof(CanPair));
        PairCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
    }

    internal void Reload()
    {
        var items = Profile.Consoles(Discovered);
        Psn.AddRemoteEntries(items, RemoteDevices);
        var prior = SelectedHost;
        var selection = prior?.Remote is { } remote
            ? items.Find(h => h.Remote != null && h.Remote.Uid.AsSpan().SequenceEqual(remote.Uid))
            : items.Find(h => h.Remote == null && h.Mac == prior?.Mac && h.Address == prior?.Address);
        selection ??= items.Find(h => h.Mac.Length != 0 && h.Mac == prior?.Mac) ?? items.FirstOrDefault();

        Hosts = items;
        Notify(nameof(Hosts));
        SelectedHost = selection;
        Notify(nameof(IsEmpty));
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
        return RemoteQuery = LoadRemoteHosts(remoteLifetime.Token);
    }

    private async Task<List<RemoteConsole>> LoadRemoteHosts(CancellationToken cancel)
    {
        try
        {
            string token = await PsnLogin.AccessToken(Profile, cancel);
            cancel.ThrowIfCancellationRequested();
            var devices = token.Length == 0 ? [] : await Psn.DevicesAsync(token, false, cancel);
            cancel.ThrowIfCancellationRequested();
            UpdatePsnAccount();
            RemoteDevices = devices;
            Reload();
            return devices;
        }
        catch (PsnAuthorizationExpiredException) when (!cancel.IsCancellationRequested)
        {
            UpdatePsnAccount(expired: true);
            throw;
        }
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
        remoteLifetime.Cancel();
        remoteLifetime.Dispose();
    }
}
