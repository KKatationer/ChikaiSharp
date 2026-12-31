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

    internal async Task<ConsoleEntry> FindAutomaticHostAsync(ConsoleEntry target, IReadOnlyList<ConsoleEntry> entries,
        Func<FoundHost?> directed, Action searchingPsn, Func<Task<List<RemoteConsole>>> interactive, CancellationToken cancel)
    {
        ConsoleEntry? Local()
        {
            var found = Discovered.FirstOrDefault(h => h.Mac == target.Mac && h.Ps5 == target.Ps5
                && h.Power != HostPower.Unknown) ?? directed();
            return found == null ? null : target with { Address = found.Address, Power = found.Power };
        }

        cancel.ThrowIfCancellationRequested();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ConsoleEntry? host;
        while ((host = Local()) == null && clock.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(150, cancel);
        if (host != null)
            return host;
        if (!target.Ps5 && target.Address.Length > 0)
            return target;

        searchingPsn();
        var devices = await AutomaticDevicesAsync(target, Local, interactive, cancel);
        cancel.ThrowIfCancellationRequested();
        if (!target.Ps5 && HasPsnCredentials() && !devices.Any(d => !d.Ps5))
            devices = [.. devices, Psn.PrimaryPs4()];
        return Local() ?? Psn.AutomaticRoute(target, devices, entries)
            ?? throw new InvalidOperationException("PSN 未找到所选主机。");
    }

    private async Task<List<RemoteConsole>> AutomaticDevicesAsync(ConsoleEntry target, Func<ConsoleEntry?> local,
        Func<Task<List<RemoteConsole>>> interactive, CancellationToken cancel)
    {
        try
        {
            var lookup = QueryRemoteHosts();
            while (!lookup.IsCompleted)
            {
                cancel.ThrowIfCancellationRequested();
                if (local() != null)
                    return [];
                await Task.WhenAny(lookup, Task.Delay(150, cancel));
            }
            var devices = await lookup;
            if (target.Address.Length > 0 || HasPsnCredentials())
                return devices;
        }
        catch (PsnAuthorizationExpiredException) when (target.Address.Length == 0)
        {
            UpdatePsnAccount(expired: true);
        }
        catch (Exception ex) when (target.Address.Length > 0 && !cancel.IsCancellationRequested
            && ex is System.Net.Http.HttpRequestException or OperationCanceledException or TimeoutException
                or PsnAuthorizationExpiredException or System.Text.Json.JsonException or FormatException
                or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine("PSN 查询失败，尝试手动地址 · " + ex.Message);
            return [];
        }
        cancel.ThrowIfCancellationRequested();
        return await interactive();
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
