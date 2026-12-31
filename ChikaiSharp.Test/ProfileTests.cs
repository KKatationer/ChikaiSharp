using System.IO;
using System.Text.Json;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.ViewModels;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class ProfileTests
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "profile.json");

    [TestCleanup]
    public void CleanUp() => directory.Delete(true);

    [TestMethod]
    public async Task AutomaticConnectionPrefersLocalEvenWhenPsnReturnsLater()
    {
        using var model = new MainWindowViewModel(new Profile(FileName), () => { }, () => { });
        var host = new ConsoleEntry("PS5", "", "001122334455", "", true, true);
        var found = new FoundHost("192.0.2.1", host.Name, host.Mac, true, HostPower.Ready, "");
        bool queried = false;
        Task<List<RemoteConsole>> Login()
        {
            model.Discovered = [found];
            return Task.FromResult<List<RemoteConsole>>([new RemoteConsole(host.Name, new byte[32], true)]);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var result = await model.FindAutomaticHostAsync(host, [host], () => null, () => queried = true, Login, timeout.Token);
        Assert.IsTrue(queried);
        Assert.IsNull(result.Remote);
        Assert.AreEqual(found.Address, result.Address);
        Assert.AreEqual(HostPower.Ready, result.Power);
    }

    [TestMethod]
    public async Task CancelingLocalSearchDoesNotStartPsnLogin()
    {
        using var model = new MainWindowViewModel(new Profile(FileName), () => { }, () => { });
        var host = new ConsoleEntry("PS5", "", "001122334455", "", true, true);
        using var cancel = new CancellationTokenSource();
        var pending = model.FindAutomaticHostAsync(host, [host], () => null, () => Assert.Fail("PSN lookup"),
            () => throw new InvalidOperationException("Unexpected login"), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }

    [TestMethod]
    public void PsnAccountStateTracksLoginExpiryAndSignOut()
    {
        var profile = new Profile(FileName);
        using var model = new MainWindowViewModel(profile, () => { }, () => { });
        model.UpdatePsnAccount();
        Assert.IsFalse(model.PsnSignedIn);
        Assert.IsFalse(model.PsnExpired);
        profile.Set("psn_refresh_token", "test");
        model.UpdatePsnAccount();
        Assert.IsTrue(model.PsnSignedIn);
        Assert.IsFalse(model.PsnExpired);
        model.UpdatePsnAccount(expired: true);
        Assert.IsFalse(model.PsnSignedIn);
        Assert.IsTrue(model.PsnExpired);
        profile.ClearPsn();
        model.UpdatePsnAccount();
        Assert.IsFalse(model.PsnSignedIn);
        Assert.IsFalse(model.PsnExpired);
    }

    [TestMethod]
    public void EditingManualAddressPreservesIdAndRejectsDuplicates()
    {
        var profile = new Profile(FileName);
        profile.AddManual("old.local", "");
        var target = profile.Consoles([]).Single();
        int id = target.ManualIndex;
        profile.AddManual("other.local", "");
        profile.SaveManual(target, "new.local");
        Assert.ThrowsExactly<InvalidOperationException>(() => profile.SaveManual(target, "OTHER.local"));
        var saved = new Profile(FileName).Consoles([]);
        Assert.AreEqual(2, saved.Count);
        Assert.AreEqual("new.local", saved.Single(h => h.ManualIndex == id).Address);
        Assert.AreEqual("other.local", saved.Single(h => h.ManualIndex != id).Address);
    }

    [TestMethod]
    [DataRow((int)HostPower.Ready, "在线")]
    [DataRow((int)HostPower.Standby, "待机")]
    [DataRow((int)HostPower.Unknown, "未知")]
    public void ManualResponseKeepsPsnVisible(int power, string state)
    {
        const string mac = "00FF01020304";
        var profile = new Profile(FileName);
        profile.StoreRegistration("", new PairedHost(1000000, "PS5", Convert.FromHexString(mac),
            "0123456789abcdef"u8.ToArray(), new byte[16], 0, "", "", "", "", ""));
        var saved = profile.Consoles([]).Single();
        Assert.AreEqual("未知", saved.State);
        Assert.AreEqual("—", saved.DisplayAddress);
        profile.AddManual("old.local", "");
        var unpaired = profile.Consoles([]).Single(h => h.ManualIndex > 0);
        Assert.IsTrue(unpaired.NeedsAssociation);
        profile.RemoveManual(unpaired.ManualIndex);
        profile.SaveManual(saved, "old.local");
        var target = profile.Consoles([]).Single();
        profile.SaveManual(target, "console.local");
        var manual = profile.Consoles([]).Single();
        Assert.AreEqual(target.ManualIndex, manual.ManualIndex);
        Assert.AreEqual(mac, manual.Mac);
        Assert.AreEqual("console.local", manual.Address);
        Assert.IsFalse(manual.NeedsAssociation);
        var found = new FoundHost(manual.Address, manual.Name, mac, true, (HostPower)power, "");
        RemoteConsole[] devices = [new(manual.Name, new byte[32], true)];
        var entries = profile.Consoles([found]);
        Psn.AddRemoteEntries(entries, devices);
        Assert.AreEqual(2, entries.Count);
        var local = entries.Single(h => h.Remote == null);
        Assert.IsTrue(local.CanOpenHostMenu);
        Assert.AreEqual(state, local.State);
        Assert.AreEqual(manual.Address, local.Address);
        Assert.AreEqual(manual.ManualIndex, local.ManualIndex);
        var remote = entries.Single(h => h.Remote != null);
        Assert.IsFalse(remote.CanOpenHostMenu);
        Assert.IsFalse((remote with { Registered = false }).CanOpenHostMenu);
        Assert.AreEqual("PSN远程", remote.State);
        Assert.AreEqual(mac, remote.Mac);
        Assert.IsTrue(remote.Registered);
        Assert.IsFalse(remote.Discovered);
        Assert.IsFalse(remote.IsManual);
        Assert.AreEqual(HostPower.Unknown, remote.Power);
        Assert.AreEqual("—", remote.DisplayAddress);
        entries = profile.Consoles([]);
        Psn.AddRemoteEntries(entries, devices);
        Assert.AreEqual("未知", entries.Single(h => h.Remote == null).State);
        Assert.AreEqual("PSN远程", entries.Single(h => h.Remote != null).State);
        Assert.IsFalse(entries.Single(h => h.Remote != null).IsManual);
        Assert.IsTrue(manual.IsManual);
        profile.RemoveManual(manual.ManualIndex);
        var paired = profile.Consoles([]).Single();
        Assert.IsFalse(paired.IsManual);
        Assert.IsTrue(paired.Registered);
        Assert.AreEqual(mac, paired.Mac);
    }

    [TestMethod]
    public void PsnSelectionFollowsDeviceAcrossDiscoveryAndReordering()
    {
        using var model = new MainWindowViewModel(new Profile(FileName), () => { }, () => { });
        var first = new RemoteConsole("PS5", [1], true);
        var second = new RemoteConsole("PS5", [2], true);
        model.RemoteDevices = [first, second, first];
        model.Reload();
        Assert.AreEqual(2, model.Hosts.Count);
        model.SelectedHost = model.Hosts[1];
        var refreshed = second with { Uid = [2] };
        model.RemoteDevices = [refreshed, first];
        model.Discovered = [new FoundHost("192.0.2.1", "PS5", "00FF01020304", true, HostPower.Ready, "")];
        model.Reload();
        Assert.AreEqual(3, model.Hosts.Count);
        Assert.AreSame(refreshed, model.SelectedHost?.Remote);
        Assert.IsFalse(model.SelectedHost!.Registered);
        Assert.AreEqual("PSN远程", model.SelectedHost.State);
        model.ResetRemoteHosts();
        model.Reload();
        Assert.AreEqual("在线", model.Hosts.Single().State);
    }

    [TestMethod]
    public void LegacyHiddenHostsAreDiscoverableWithoutErasingOldSettings()
    {
        const string mac = "112233445566";
        ProfileStore.Update(FileName, data => data.HiddenHosts.Add(new(Convert.FromHexString(mac), "PS5")));
        var profile = new Profile(FileName);
        var found = new FoundHost("192.0.2.1", "PS5", mac, true, HostPower.Ready, "");
        var entry = profile.Consoles([found]).Single();
        Assert.AreEqual(mac, entry.Mac);
        Assert.IsFalse(entry.IsManual);
        Assert.IsFalse(entry.Registered);
        profile.PlaybackVolume = 42;
        Assert.AreEqual("PS5", ProfileStore.Load(FileName).HiddenHosts.Single().Name);
    }

    [TestMethod]
    public async Task PsnRegistrationSavesBeforeOpeningSessionAndSurvivesTimeout()
    {
        const string mac = "001122334455";
        var profile = new Profile(FileName);
        var host = new ConsoleEntry("PS5", "", "", "", true, false);
        var device = new ConsoleDevice(host, [], [], _ => { }, () => Assert.Fail("Unexpected LAN wake"));
        var registration = new PairedHost(1000000, "PS5", Convert.FromHexString(mac),
            "0123456789abcdef"u8.ToArray(), new byte[16], 0, "", "", "", "", "");

        Task<LocalSessionRequest> Open(byte[] key, Action waiting, CancellationToken token)
        {
            CollectionAssert.AreEqual(registration.RegKey, key);
            Assert.AreEqual(mac, device.Mac);
            Assert.IsTrue(profile.Consoles([]).Single(c => c.Mac == mac).Registered);
            return Task.FromException<LocalSessionRequest>(new TimeoutException());
        }

        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            device.OpenRemoteAsync(profile, registration, true, Open, CancellationToken.None));
        CollectionAssert.AreEqual(registration.RegKey, new Profile(FileName).SessionKeys(mac).RegKey);
    }

    [TestMethod]
    public async Task RemoteLoginRejectsChangedAccountBeforeCreatingTransport()
    {
        var profile = new Profile(FileName);
        var host = new ConsoleEntry("PS5", "", "", "", true, true);
        var remote = new RemoteConsole(host.Name, new byte[32], true);
        var messages = new List<string>();
        var device = new ConsoleDevice(host, [], [], messages.Add, () => Assert.Fail("Unexpected LAN wake"));

        Task Connect(Func<CancellationToken, Task<string>> login)
        {
            return device.ConnectRemoteAsync(
                profile,
                remote,
                false,
                null,
                login,
                _ => Assert.Fail("Unexpected transport progress"),
                (_, _, _) => Assert.Fail("Unexpected stream"),
                CancellationToken.None);
        }

        try
        {
            await Assert.ThrowsExactlyAsync<FormatException>(() => Connect(_ => Task.FromResult("unused")));
            Assert.AreEqual(0, messages.Count);
            await device.DisconnectAsync();

            profile.Set("psn_account_id", Convert.ToBase64String(new byte[8]));
            await Connect(_ => Task.FromResult(string.Empty));
            Assert.AreEqual("已取消 PSN 登录。", messages.Last());
            Assert.IsNull(device.Current?.Remote);
            await device.DisconnectAsync();

            Task<string> ChangeAccount(CancellationToken token)
            {
                profile.Set("psn_account_id", Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
                return Task.FromResult("unused");
            }

            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Connect(ChangeAccount));
            StringAssert.Contains(error.Message, "PSN 账号已更换");
            Assert.IsNull(device.Current?.Remote);
            Assert.IsNull(device.Session);
        }
        finally
        {
            await device.DisconnectAsync();
        }
    }

    [TestMethod]
    public void StartupModesRoundTripAsWindowedOrFullscreen()
    {
        var profile = new Profile(FileName);
        var options = new DisplayOptionsViewModel(profile);
        CollectionAssert.AreEqual(new[] { "窗口", "全屏" }, options.Modes.ToArray());
        Assert.AreEqual(0, options.Mode);

        options.Mode = 1;
        options.Save(profile);
        Assert.AreEqual("Fullscreen", profile.Setting("window_type", ""));
        Assert.AreEqual(1, new DisplayOptionsViewModel(profile).Mode);

        options.Mode = 0;
        options.Save(profile);
        Assert.AreEqual("Windowed", profile.Setting("window_type", ""));
        Assert.AreEqual(0, new DisplayOptionsViewModel(profile).Mode);
    }

    [TestMethod]
    public void SettingsAndRenderingPersistInOneDocument()
    {
        var original = new Profile(FileName);
        original.PlaybackVolume = 42;
        var second = new Profile(FileName);
        Assert.AreEqual(42, second.PlaybackVolume);
        second.WriteSettings(new()
        {
            ["settings/audio_volume"] = 90
        });
        second.SetRenderOptions(new()
        {
            ["deband"] = "no",
            ["frame_mixer"] = "linear",
        });
        Assert.AreEqual(90, original.PlaybackVolume);
        Assert.AreEqual(90, new Profile(FileName).PlaybackVolume);
        Assert.AreEqual("no", original.RenderOptions()["deband"]);
        Assert.AreEqual("linear", second.Setting("placebo_frame_mixer", ""));
        using var json = JsonDocument.Parse(File.ReadAllBytes(FileName));
        var root = json.RootElement;
        Assert.AreEqual(90, root.GetProperty("settings").GetProperty("audio_volume").GetInt32());
        Assert.AreEqual("no", root.GetProperty("renderOptions").GetProperty("deband").GetString());
        Assert.IsFalse(root.TryGetProperty("profiles", out _));
        Assert.IsFalse(root.TryGetProperty("currentProfile", out _));
        Assert.IsFalse(root.TryGetProperty("name", out _));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0000")]
    [DataRow("0123")]
    public void FileRoundTripsBinaryFieldsAndHostLists(string pin)
    {
        const string mac = "00FF01020304";
        byte[] key = [0, 255, 128, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
        var profile = new Profile(FileName) { AutoConnectMac = mac };
        var host = new PairedHost(
            Target: 1000000,
            Name: "PS5",
            Mac: Convert.FromHexString(mac),
            RegKey: "0123456789abcdef"u8.ToArray(),
            Key: key,
            KeyType: 0,
            Pin: pin,
            Ssid: "",
            Bssid: "",
            ApKey: "",
            ApName: "");
        profile.StoreRegistration("console", host);
        var backup = Path.Combine(directory.FullName, "backup.json");
        File.Copy(FileName, backup);
        using var json = JsonDocument.Parse(File.ReadAllBytes(FileName));
        var data = json.RootElement;
        Assert.AreEqual(
            Convert.ToBase64String(key),
            data.GetProperty("registeredHosts")[0].GetProperty("key").GetString());
        Assert.AreEqual("AP8BAgME", data.GetProperty("autoConnectMac").GetString());
        profile.RemoveRegistration(mac);
        Assert.IsFalse(profile.Consoles([]).Single().Registered);
        File.Copy(backup, FileName, overwrite: true);
        var restored = new Profile(FileName);
        Assert.AreEqual(mac, restored.AutoConnectMac);
        CollectionAssert.AreEqual(key, restored.SessionKeys(mac).Key);
        Assert.AreEqual(pin, restored.SessionKeys(mac).Pin);
        Assert.AreEqual(0x0123456789abcdefUL, restored.Credential(mac));
        Assert.AreEqual("console", restored.Consoles([]).Single().Address);
    }

    [TestMethod]
    public void CorruptFileIsNotReplacedOnWrite()
    {
        var profile = new Profile(FileName);
        File.WriteAllText(FileName, "{");
        Assert.Throws<JsonException>(() => profile.PlaybackVolume = 1);
        Assert.AreEqual("{", File.ReadAllText(FileName));
    }
}
