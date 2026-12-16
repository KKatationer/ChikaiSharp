using System.Globalization;
using System.Text;
using Microsoft.Win32;
using ChikaiSharp.Services;

namespace ChikaiSharp.Models;

// Keep the QSettings value encoding and one-based arrays for INI compatibility.
internal sealed class Profile
{
    private const string Default = @"Software\ChikaiSharp\Profiles";
    public string Name { get; }
    private readonly string defaultPath;
    private string Root => Name.Length == 0 ? defaultPath : defaultPath + "-" + Name;

    public Profile()
        : this(RegistryImport.InitializeProfilePath(Default, @"Software\Chiaki")) { }

    internal Profile(string defaultPath)
    {
        this.defaultPath = defaultPath;
        using var key = Registry.CurrentUser.OpenSubKey(defaultPath + @"\settings");
        Name = ReadName(key?.GetValue("current_profile"));
        if (Name.Contains('\\'))
            throw new FormatException("配置名称含无效字符。");
    }

    private static string ReadName(object? raw) =>
        raw is string name ? (name.StartsWith("@@") ? name[1..] : name) : "";

    private static string StoreName(string name) => name.StartsWith('@') ? "@" + name : name;

    public List<string> ProfileNames()
    {
        using var catalog = Registry.CurrentUser.OpenSubKey(defaultPath + @"\profiles");
        int count = Convert.ToInt32(catalog?.GetValue("size", 0));
        var names = new List<string> { "" };
        for (int i = 1; i <= count; ++i)
        {
            using var entry = catalog!.OpenSubKey($@"{i}\settings");
            string name = ReadName(entry?.GetValue("profile_name"));
            if (name.Length > 0 && !name.Contains('\\'))
                names.Add(name);
        }
        return names;
    }

    public Profile ChangeProfile(
        string name,
        bool create = false,
        bool delete = false
    )
    {
        if (
            name.Contains('\\')
            || name.Contains('/')
            || name.Any(char.IsControl)
            || name.Length > 248
        )
            throw new ArgumentException("配置名称含无效字符或过长。");
        using var mutex = new Mutex(false, @"Local\ChikaiSharp.Profiles");
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException) { }
        try
        {
            var names = ProfileNames();
            int index = names.FindIndex(value =>
                value.Equals(name, StringComparison.OrdinalIgnoreCase)
            );
            if (create && index >= 0)
                throw new ArgumentException("配置名称已存在。");
            if (!create && index < 0)
                throw new InvalidOperationException("此配置已被移除。");
            using var settings = Registry.CurrentUser.CreateSubKey(defaultPath + @"\settings");
            if (create)
                names.Add(name);
            else
                name = names[index];
            if (delete)
            {
                if (
                    name.Length == 0
                    || name.Equals(
                        ReadName(settings.GetValue("current_profile")),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    throw new InvalidOperationException("请先切换到其他配置，再删除此配置。");
                Registry.CurrentUser.DeleteSubKeyTree(defaultPath + "-" + name, false);
                names.RemoveAt(index);
            }
            if (create || delete)
            {
                using var catalog = Registry.CurrentUser.CreateSubKey(defaultPath + @"\profiles");
                for (int i = 1; i < names.Count; ++i)
                {
                    using var row = catalog.CreateSubKey($@"{i}\settings");
                    row.SetValue("profile_name", StoreName(names[i]));
                }
                catalog.SetValue("size", names.Count - 1);
            }
            if (!delete)
                settings.SetValue("current_profile", StoreName(name));
            return new Profile(defaultPath);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private string RenderPath =>
        defaultPath[..(defaultPath.LastIndexOf('\\') + 1)] + @"pl_render_params\placebo_settings";

    internal Dictionary<string, string> RenderOptions()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RenderPath);
        var result = new Dictionary<string, string>();
        if (key?.GetValue("version") == null)
        {
            result["upscaler"] = "ewa_lanczos";
            result["deinterlace"] = "no";
            result["deinterlace_preset"] = "default";
            result["deinterlace_algo"] = "yadif";
            result["deinterlace_skip_spatial"] = "no";
            result["deband"] = "yes";
            result["peak_detect_preset"] = result["color_map_preset"] = "high_quality";
            result["contrast_recovery"] = "0.3";
            result["peak_percentile"] = "99.995";
        }
        if (key != null)
            foreach (string name in key.GetValueNames())
                if (name is not ("version" or "frame_mixer"))
                    result[name] = Convert.ToString(
                        key.GetValue(name),
                        CultureInfo.InvariantCulture
                    ) ?? "";
        return result;
    }

    internal void SetRenderOptions(Dictionary<string, string> options)
    {
        int split = defaultPath.LastIndexOf('\\');
        string parent = defaultPath[..split];
        string render = RenderPath[(split + 1)..].Replace('\\', '/') + "/";
        using var existing = Registry.CurrentUser.OpenSubKey(RenderPath);
        var previous = (existing?.GetValueNames() ?? []).ToDictionary(
            name => render + name,
            _ => (object)""
        );
        var values = options.ToDictionary(e => render + e.Key, e => (object)e.Value);
        values[render + "version"] = "0";
        if (
            options.TryGetValue("frame_mixer", out var mixer)
            && mixer is "none" or "oversample" or "hermite" or "linear" or "cubic"
        )
        {
            values.Remove(render + "frame_mixer");
            values[Root[(split + 1)..] + "/settings/placebo_frame_mixer"] = mixer;
        }
        else if (!options.ContainsKey("frame_mixer"))
        {
            // Other profiles can still inherit the old shared value until they choose their own.
            previous.Remove(render + "frame_mixer");
        }
        RegistryImport.Replace(parent, previous, values);
    }

    internal void WriteSettings(Dictionary<string, object> values) =>
        RegistryImport.Replace(Root, new(), values);

    public void Export(string file)
    {
        var values = QtSettingsFile.Snapshot(Root);
        values["settings/this_profile"] = StoreName(Name);
        values["settings/hw_decoder"] = "auto";
        QtSettingsFile.Write(file, values);
    }

    public Profile Import(Dictionary<string, object> values)
    {
        string name = ReadName(values.GetValueOrDefault("settings/this_profile"));
        if (
            name.Contains('\\')
            || name.Contains('/')
            || name.Any(char.IsControl)
            || name.Length > 248
        )
            throw new FormatException("备份中的配置名称无效。");
        string root = name.Length == 0 ? defaultPath : defaultPath + "-" + name;
        RegistryImport.Replace(root, QtSettingsFile.Snapshot(root), values);
        return ChangeProfile(
            name,
            create: !ProfileNames().Contains(name, StringComparer.OrdinalIgnoreCase)
        );
    }

    public string Setting(string name, string fallback)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Root + @"\settings");
        if (key?.GetValue(name) is { } configured)
            return configured.ToString() ?? fallback;
        if (name == "placebo_frame_mixer")
        {
            using var render = Registry.CurrentUser.OpenSubKey(RenderPath);
            var mixer = render?.GetValue("frame_mixer")?.ToString()?.Trim().ToLowerInvariant();
            return mixer is "none" or "oversample" or "hermite" or "linear" or "cubic"
                ? mixer
                : fallback;
        }
        if (
            name
            is "resolution_local_ps5"
                or "fps_local_ps5"
                or "codec_local_ps5"
                or "bitrate_local_ps5"
        )
            return key?.GetValue(name[..name.IndexOf('_')])?.ToString() ?? fallback;
        return fallback;
    }

    internal int Number(string key, int fallback, int min, int max) =>
        int.TryParse(Setting(key, ""), out int n) && n >= min && n <= max ? n : fallback;

    public string AudioOutputDevice
    {
        get => Setting("audio_out_device", "");
        set => Set("audio_out_device", value);
    }
    public int PlaybackVolume
    {
        get =>
            int.TryParse(Setting("audio_volume", "128"), out int value)
                ? Math.Clamp(value, 0, 128)
                : 128;
        set => Set("audio_volume", Math.Clamp(value, 0, 128));
    }

    internal string AutoConnectMac
    {
        get
        {
            using var settings = Registry.CurrentUser.OpenSubKey(Root + @"\settings");
            var bytes = ReadBytes(settings?.GetValue("auto_connect_mac"));
            return bytes.Length == 6 ? Convert.ToHexString(bytes) : "";
        }
        set
        {
            using var settings = Registry.CurrentUser.CreateSubKey(Root + @"\settings");
            SetBytes(settings, "auto_connect_mac", Convert.FromHexString(value));
        }
    }

    public void Set(string name, object value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Root + @"\settings");
        key.SetValue(name, value);
    }

    // Qt encodes QByteArray as Latin-1 within @ByteArray(...), stored as UTF-16 REG_BINARY when it contains NUL.
    internal static byte[] ReadBytes(object? value)
    {
        string? text = value is byte[] bytes
            ? Encoding.Unicode.GetString(bytes).TrimEnd('\0')
            : value as string;
        return
            text is not null
            && text.StartsWith("@ByteArray(", StringComparison.Ordinal)
            && text.EndsWith(')')
            ? Encoding.Latin1.GetBytes(text[11..^1])
            : [];
    }

    private static void SetBytes(RegistryKey row, string name, byte[] bytes)
    {
        var encoded = "@ByteArray(" + Encoding.Latin1.GetString(bytes) + ")";
        if (encoded.Contains('\0'))
            row.SetValue(name, Encoding.Unicode.GetBytes(encoded), RegistryValueKind.Binary);
        else
            row.SetValue(name, encoded);
    }

    private List<T> Rows<T>(string group, Func<int, RegistryKey, T> read)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Root + "\\" + group);
        var result = new List<T>();
        if (key == null)
            return result;
        int size = Convert.ToInt32(key.GetValue("size", 0));
        foreach (string child in key.GetSubKeyNames())
        {
            if (!int.TryParse(child, out int index) || index < 1 || index > size)
                continue;
            using var row = key.OpenSubKey(child);
            if (row != null)
                result.Add(read(index, row));
        }
        return result;
    }

    private int WriteRow(string group, int index, Action<RegistryKey> write)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Root + "\\" + group);
        int size = Convert.ToInt32(key.GetValue("size", 0));
        if (index == 0)
            index = size + 1;
        using var row = key.CreateSubKey(index.ToString(CultureInfo.InvariantCulture));
        write(row);
        if (index > size)
            key.SetValue("size", index);
        return index;
    }

    private static string Mac(RegistryKey row, string field) =>
        Convert.ToHexString(ReadBytes(row.GetValue(field)));

    private List<(int Index, string Mac, string Name, bool Ps5)> Registered() =>
        Rows("registered_hosts", (i, r) =>
            (
                i,
                Mac(r, "server_mac"),
                r.GetValue("server_nickname") as string ?? "",
                Convert.ToInt32(r.GetValue("target", 0)) >= 1000000
            )
        );

    private const string HiddenGroup = "hidden_hosts";

    private List<(int Index, string Mac, string Name)> HiddenRows() => Rows(HiddenGroup, (i, row) =>
        {
            string name = row.GetValue("server_nickname") as string ?? "";
            return (i, Mac(row, "server_mac"), name.StartsWith("@@") ? name[1..] : name);
        });

    public Dictionary<string, string> HiddenConsoles()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in HiddenRows())
            if (row.Mac.Length == 12)
                result[row.Mac] = row.Name;
        return result;
    }

    // Discovery may rename an existing entry. Only an explicit hide may append one.
    public void SetHidden(string mac, string? name, bool addIfMissing = false)
    {
        if (mac.Length != 12 || !mac.All(char.IsAsciiHexDigit))
            throw new ArgumentException("主机标识无效。");

        using var mutex = new Mutex(false, @"Local\ChikaiSharp.HiddenHosts");
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        { /* Reread the array after an interrupted write. */
        }
        try
        {
            var matches = HiddenRows()
                .Where(h => h.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (name != null)
            {
                if (matches.Count == 0 && !addIfMissing)
                    return;
                if (
                    addIfMissing
                    && Registered().Any(h => h.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase))
                )
                    return;
                int index = matches.Count == 0 ? 0 : matches[^1].Index;
                WriteRow(HiddenGroup, index, row =>
                {
                    row.SetValue("server_nickname", name.StartsWith('@') ? "@" + name : name);
                    SetBytes(row, "server_mac", Convert.FromHexString(mac));
                });
                return;
            }

            if (matches.Count == 0)
                return;
            using var group = Registry.CurrentUser.OpenSubKey(Root + "\\" + HiddenGroup, true)!;
            int size = Convert.ToInt32(group.GetValue("size", 0));
            foreach (var host in matches.OrderByDescending(h => h.Index))
            {
                string last = size.ToString(CultureInfo.InvariantCulture);
                if (host.Index != size)
                {
                    using var tail = group.OpenSubKey(last);
                    string target = host.Index.ToString(CultureInfo.InvariantCulture);
                    if (tail == null)
                        group.DeleteSubKey(target, false);
                    else
                    {
                        using var row = group.CreateSubKey(target);
                        foreach (string field in tail.GetValueNames())
                            row.SetValue(field, tail.GetValue(field)!, tail.GetValueKind(field));
                    }
                }
                group.SetValue("size", --size);
                group.DeleteSubKey(last, false);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    public List<ConsoleEntry> Consoles(IReadOnlyList<FoundHost> discovered)
    {
        var registered = Registered();
        var hidden = HiddenConsoles();
        var entries = new List<ConsoleEntry>();
        foreach (var host in discovered)
        {
            var match = registered.Find(r => r.Mac == host.Mac);
            if (hidden.TryGetValue(host.Mac, out var nickname))
            {
                if (match.Index == 0)
                {
                    if (nickname != host.Name)
                        SetHidden(host.Mac, host.Name);
                    continue;
                }
                SetHidden(host.Mac, null);
                hidden.Remove(host.Mac);
            }
            string state = host.Power switch
            {
                HostPower.Ready => "在线",
                HostPower.Standby => "待机",
                _ => "未知",
            };
            entries.Add(
                new ConsoleEntry(
                    match.Index > 0 ? match.Name : host.Name,
                    host.Address,
                    host.Mac,
                    state,
                    host.Ps5,
                    match.Index > 0,
                    Game: host.Game
                )
                {
                    Power = host.Power,
                    Discovered = true,
                    TitleId = host.TitleId,
                }
            );
        }
        var manual = Rows("manual_hosts", (i, r) =>
            (
                Index: i,
                Id: Convert.ToInt32(r.GetValue("id", -1)),
                Addr: r.GetValue("host") as string ?? "",
                Mac: Mac(r, "registered_mac")
            )
        );
        foreach (var host in manual.Where(h => h.Id >= 0 && h.Addr.Length > 0))
        {
            var match = registered.Find(r => r.Mac == host.Mac);
            int duplicate = entries.FindIndex(e =>
                e.Address.Equals(host.Addr, StringComparison.OrdinalIgnoreCase)
            );
            if (duplicate >= 0)
                entries[duplicate] = entries[duplicate] with { ManualIndex = host.Index };
            else
                entries.Add(
                    new(
                        match.Index > 0 ? match.Name : host.Addr,
                        host.Addr,
                        match.Index > 0 ? match.Mac : "",
                        "手动地址",
                        match.Ps5,
                        match.Index > 0,
                        host.Index
                    )
                );
        }
        foreach (var host in registered.Where(r => entries.All(e => e.Mac != r.Mac)))
            entries.Add(new(host.Name, "", host.Mac, "地址未知", host.Ps5, true));
        bool privacy = Setting("streamer_mode", "false")
            .Equals("true", StringComparison.OrdinalIgnoreCase);
        return entries.Select(h => h with { StreamerMode = privacy }).ToList();
    }

    public void AddManual(string address, string mac)
    {
        var existing = Rows("manual_hosts", (i, r) =>
            (
                Index: i,
                Id: Convert.ToInt32(r.GetValue("id", -1)),
                Address: r.GetValue("host") as string
            )
        );
        var match = existing.Find(h =>
            h.Id >= 0 && string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase)
        );
        WriteRow("manual_hosts", match.Index, row =>
        {
            row.SetValue(
                "id",
                match.Index > 0 ? match.Id : existing.Select(h => h.Id).DefaultIfEmpty(-1).Max() + 1
            );
            row.SetValue("host", address);
            row.SetValue("registered", mac.Length > 0 ? "true" : "false");
            SetBytes(
                row,
                "registered_mac",
                mac.Length > 0 ? Convert.FromHexString(mac) : new byte[6]
            );
        });
    }

    internal void RemoveRegistration(string mac)
    {
        var rows = Registered();
        int index = rows.Find(h => h.Mac == mac).Index;
        if (index == 0)
            return;
        string path = Root + @"\registered_hosts";
        var previous = QtSettingsFile.Snapshot(path);
        int size = Convert.ToInt32(previous["size"]);
        var next = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["size"] = size - 1,
        };
        foreach (var (key, value) in previous)
        {
            int separator = key.IndexOf('/');
            if (
                separator < 0
                || !int.TryParse(key[..separator], out int row)
                || row == index
                || row > size
            )
                continue;
            next[(row > index ? row - 1 : row) + key[separator..]] = value;
        }
        RegistryImport.Replace(path, previous, next);
    }

    internal void ClearPsn() =>
        WriteSettings(
            new()
            {
                ["settings/psn_auth_token"] = "",
                ["settings/psn_refresh_token"] = "",
                ["settings/psn_auth_token_expiry"] = "",
                ["settings/psn_account_id"] = "",
            }
        );

    public void RemoveManual(int index)
    {
        using var row = Registry.CurrentUser.OpenSubKey(Root + @"\manual_hosts\" + index, true);
        row?.SetValue("id", -1); // Same sentinel as ManualHost::LoadFromSettings.
    }

    public void SetConsolePin(string mac, string pin)
    {
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
            throw new ArgumentException("主机登录 PIN 须为 4 位数字。");
        int index = Registered().Find(h => h.Mac == mac).Index;
        using var row =
            index > 0
                ? Registry.CurrentUser.OpenSubKey(Root + @"\registered_hosts\" + index, true)
                : null;
        if (row == null || Mac(row, "server_mac") != mac)
            throw new InvalidOperationException("找不到这台已注册主机。");
        row.SetValue("console_pin", pin, RegistryValueKind.String);
    }

    public (byte[] RegKey, byte[] Key, string Pin) SessionKeys(string mac)
    {
        var index = Registered().Find(r => r.Mac == mac).Index;
        using var key = Registry.CurrentUser.OpenSubKey(Root + @"\registered_hosts\" + index);
        var reg = ReadBytes(key?.GetValue("rp_regist_key"));
        var session = ReadBytes(key?.GetValue("rp_key"));
        if (reg.Length != 16 || session.Length != 16)
            throw new InvalidOperationException("主机的配对数据不完整。");
        return (reg, session, key?.GetValue("console_pin") as string ?? "");
    }

    public ulong Credential(string mac)
    {
        var index = Registered().Find(r => r.Mac == mac).Index;
        using var key = Registry.CurrentUser.OpenSubKey(Root + @"\registered_hosts\" + index);
        var bytes = ReadBytes(key?.GetValue("rp_regist_key"));
        if (
            !ulong.TryParse(
                Native.CString(bytes),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out var credential
            )
        )
            throw new InvalidOperationException("此主机缺少有效的注册密钥。");
        return credential;
    }

    public void StoreRegistration(string address, Native.Registration host, string pin)
    {
        var mac = Convert.ToHexString(host.Mac);
        int index = Registered().Find(r => r.Mac == mac).Index;
        WriteRow("registered_hosts", index, row =>
        {
            row.SetValue("target", host.Target);
            row.SetValue("server_nickname", Native.CString(host.Name));
            row.SetValue("ap_ssid", Native.CString(host.Ssid));
            row.SetValue("ap_bssid", Native.CString(host.Bssid));
            row.SetValue("ap_key", Native.CString(host.ApKey));
            row.SetValue("ap_name", Native.CString(host.ApName));
            SetBytes(row, "server_mac", host.Mac);
            SetBytes(row, "rp_regist_key", host.RegKey);
            SetBytes(row, "rp_key", host.Key);
            row.SetValue("rp_key_type", unchecked((int)host.KeyType));
            row.SetValue("console_pin", pin);
        });
        if (address.Length > 0)
            AddManual(address, mac);
    }
}
