using System.IO;
using System.Text.Json;
using ChikaiSharp.Models;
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
        profile.SetHidden("112233445566", "@隐藏", true);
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
        Assert.AreEqual("@隐藏", restored.HiddenConsoles()["112233445566"]);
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
