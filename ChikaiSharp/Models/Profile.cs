using ChikaiSharp.Services;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace ChikaiSharp.Models;

internal sealed class Profile
{
    private readonly string file;

    internal string Folder => Path.GetDirectoryName(file)!;

    internal Profile(string file)
    {
        this.file = Path.GetFullPath(file);
    }

    public Profile()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ChikaiSharp",
            "profile.json"))
    {
    }

    private ProfileData Read() => ProfileStore.Load(file);

    private void Update(Action<ProfileData> change) => ProfileStore.Update(file, change);

    internal Dictionary<string, string> RenderOptions() => Read().RenderOptions ?? new()
    {
        ["upscaler"] = "ewa_lanczos",
        ["deinterlace"] = "no",
        ["deinterlace_preset"] = "default",
        ["deinterlace_algo"] = "yadif",
        ["deinterlace_skip_spatial"] = "no",
        ["deband"] = "yes",
        ["peak_detect_preset"] = "high_quality",
        ["color_map_preset"] = "high_quality",
        ["contrast_recovery"] = "0.3",
        ["peak_percentile"] = "99.995",
    };

    internal void SetRenderOptions(Dictionary<string, string> options) => Update(data =>
    {
        data.RenderOptions = new(options);
        data.RenderOptions.Remove("version");
        if (data.RenderOptions.Remove("frame_mixer", out var mixer)
            && mixer is "none" or "oversample" or "hermite" or "linear" or "cubic")
            data.Settings["placebo_frame_mixer"] = JsonSerializer.SerializeToElement(mixer);
    });

    public string Setting(string name, string fallback) => Read().Settings.TryGetValue(name, out var value) ? value.ToString() : fallback;

    internal int Number(string key, int fallback, int min, int max) => int.TryParse(Setting(key, ""), out int n) && n >= min && n <= max ? n : fallback;

    public string AudioOutputDevice
    {
        get => Setting("audio_out_device", "");
        set => Set("audio_out_device", value);
    }

    public int PlaybackVolume
    {
        get => int.TryParse(Setting("audio_volume", "128"), out int value)
            ? Math.Clamp(value, 0, 128)
            : 128;
        set => Set("audio_volume", Math.Clamp(value, 0, 128));
    }

    internal string AutoConnectMac
    {
        get => Convert.ToHexString(Read().AutoConnectMac);
        set => Update(data => data.AutoConnectMac = Convert.FromHexString(value));
    }

    public void Set(string name, object value) => Update(data => data.Settings[name] = JsonSerializer.SerializeToElement(value));

    internal void WriteSettings(Dictionary<string, object> values) => Update(data =>
    {
        foreach (var (key, value) in values)
        {
            string name = key.StartsWith("settings/", StringComparison.Ordinal) ? key[9..] : key;
            data.Settings[name] = JsonSerializer.SerializeToElement(value);
        }
    });

    internal void ClearPsn() => WriteSettings(new()
    {
        ["psn_auth_token"] = "",
        ["psn_refresh_token"] = "",
        ["psn_auth_token_expiry"] = "",
        ["psn_account_id"] = "",
    });

    private static bool Matches(byte[] bytes, string mac) => Convert.ToHexString(bytes).Equals(mac, StringComparison.OrdinalIgnoreCase);

    public Dictionary<string, string> HiddenConsoles()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in Read().HiddenHosts)
            result[Convert.ToHexString(host.Mac)] = host.Name;
        return result;
    }

    public void SetHidden(string mac, string? name, bool addIfMissing = false)
    {
        if (mac.Length != 12 || !mac.All(char.IsAsciiHexDigit))
            throw new ArgumentException("主机标识无效。");

        Update(data =>
        {
            if (addIfMissing && name != null && data.RegisteredHosts.Any(h => Matches(h.Mac, mac)))
                return;
            int removed = data.HiddenHosts.RemoveAll(h => Matches(h.Mac, mac));
            if (name != null && (removed > 0 || addIfMissing))
                data.HiddenHosts.Add(new(Convert.FromHexString(mac), name));
        });
    }

    public List<ConsoleEntry> Consoles(IReadOnlyList<FoundHost> discovered)
    {
        var data = Read();
        var entries = new List<ConsoleEntry>();
        foreach (var host in discovered)
        {
            var match = data.RegisteredHosts.Find(h => Matches(h.Mac, host.Mac));
            var hidden = data.HiddenHosts.Find(h => Matches(h.Mac, host.Mac));
            if (hidden != null)
            {
                if (match == null)
                {
                    if (hidden.Name != host.Name)
                        SetHidden(host.Mac, host.Name);
                    continue;
                }
                SetHidden(host.Mac, null);
            }
            string state = host.Power switch
            {
                HostPower.Ready => "在线",
                HostPower.Standby => "待机",
                _ => "未知",
            };
            entries.Add(new ConsoleEntry(
                match?.Name ?? host.Name,
                host.Address,
                host.Mac,
                state,
                host.Ps5,
                match != null,
                Game: host.Game)
            {
                Power = host.Power,
                Discovered = true,
                TitleId = host.TitleId,
            });
        }
        foreach (var host in data.ManualHosts.Where(h => h.Address.Length > 0))
        {
            var match = data.RegisteredHosts.Find(h => h.Mac.AsSpan().SequenceEqual(host.Mac));
            int duplicate = entries.FindIndex(e => e.Address.Equals(host.Address, StringComparison.OrdinalIgnoreCase));
            if (duplicate >= 0)
                entries[duplicate] = entries[duplicate] with { ManualIndex = host.Id };
            else
                entries.Add(new(
                    match?.Name ?? host.Address,
                    host.Address,
                    match == null ? "" : Convert.ToHexString(match.Mac),
                    "手动地址",
                    match?.Ps5 ?? false,
                    match != null,
                    host.Id));
        }
        foreach (var host in data.RegisteredHosts.Where(h => entries.All(e => !Matches(h.Mac, e.Mac))))
        {
            entries.Add(new(
                host.Name,
                "",
                Convert.ToHexString(host.Mac),
                "地址未知",
                host.Ps5,
                true));
        }
        bool privacy = data.Settings.TryGetValue("streamer_mode", out var flag) && flag.ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        return entries.Select(h => h with { StreamerMode = privacy }).ToList();
    }

    private static void AddManual(ProfileData data, string address, byte[] mac)
    {
        var hosts = data.ManualHosts;
        int index = hosts.FindIndex(h => h.Address.Equals(address, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            hosts[index] = new(hosts[index].Id, address, mac);
        else
        {
            int id = checked(hosts.Select(h => h.Id).DefaultIfEmpty().Max() + 1);
            hosts.Add(new(id, address, mac));
        }
    }

    public void AddManual(string address, string mac) => Update(data => AddManual(data, address, Convert.FromHexString(mac)));

    public void RemoveManual(int index) => Update(data => data.ManualHosts.RemoveAll(h => h.Id == index));

    internal void RemoveRegistration(string mac) => Update(data => data.RegisteredHosts.RemoveAll(h => Matches(h.Mac, mac)));

    public void SetConsolePin(string mac, string pin)
    {
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
            throw new ArgumentException("主机登录 PIN 须为 4 位数字。");

        Update(data =>
        {
            int index = data.RegisteredHosts.FindIndex(h => Matches(h.Mac, mac));
            if (index < 0)
                throw new InvalidOperationException("找不到这台已注册主机。");
            data.RegisteredHosts[index] = data.RegisteredHosts[index] with { Pin = pin };
        });
    }

    public (byte[] RegKey, byte[] Key, string Pin) SessionKeys(string mac)
    {
        var host = Read().RegisteredHosts.Find(h => Matches(h.Mac, mac))
            ?? throw new InvalidOperationException("主机的配对数据不完整。");
        return (host.RegKey, host.Key, host.Pin);
    }

    public ulong Credential(string mac)
    {
        var bytes = SessionKeys(mac).RegKey;
        if (!ulong.TryParse(
            PairedHost.RegistrationKeyText(bytes),
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var credential))
            throw new InvalidOperationException("此主机缺少有效的注册密钥。");
        return credential;
    }

    public void StoreRegistration(string address, PairedHost host) => Update(data =>
    {
        int index = data.RegisteredHosts.FindIndex(h => h.Mac.AsSpan().SequenceEqual(host.Mac));
        if (index < 0)
            data.RegisteredHosts.Add(host);
        else
            data.RegisteredHosts[index] = host;

        if (address.Length > 0)
            AddManual(data, address, host.Mac);
    });
}