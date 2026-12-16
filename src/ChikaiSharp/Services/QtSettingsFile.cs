using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ChikaiSharp.Services;

internal static class QtSettingsFile
{
    private static bool IsLegacyKeyboardSetting(string path) =>
        path.StartsWith("keymap/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("settings/keyboard_enabled", StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, object> Snapshot(string root)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(root);
        if (key != null)
            Visit(key, "");
        return result;

        void Visit(RegistryKey node, string prefix)
        {
            foreach (string name in node.GetValueNames())
            {
                string path = prefix + name;
                if (
                    name.Length == 0
                    || IsLegacyKeyboardSetting(path)
                    || path.Equals("settings/current_profile", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                var value = node.GetValue(
                    name,
                    null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames
                );
                if (value != null)
                    result.Add(path, value);
            }
            foreach (string child in node.GetSubKeyNames())
            {
                if (
                    prefix.Length == 0
                    && child.Equals("profiles", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                using var sub = node.OpenSubKey(child);
                if (sub != null)
                    Visit(sub, prefix + child + "/");
            }
        }
    }

    private static string EscapeKey(string key) =>
        string.Concat(
            key.Select(c =>
                c == '/' ? "\\"
                : char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' ? c.ToString()
                : c < 256 ? $"%{(int)c:X2}"
                : $"%U{(int)c:X4}"
            )
        );

    private static string UnescapeKey(string text) =>
        Regex.Replace(text.Replace('\\', '/'), "%(?:U([0-9A-Fa-f]{4})|([0-9A-Fa-f]{2}))", m =>
            (
                (char)
                    Convert.ToInt32(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, 16)
            ).ToString()
        );

    private static string Quote(string value)
    {
        var s = new StringBuilder("\"");
        bool binary =
            value.StartsWith("@ByteArray(")
            || value.StartsWith("@Variant(")
            || value.StartsWith("@DateTime(");
        bool afterHex = false;
        foreach (char c in value)
        {
            if (c < ' ' || binary && c >= 127 || afterHex && char.IsAsciiHexDigit(c))
            {
                s.Append("\\x").Append(((int)c).ToString("x", CultureInfo.InvariantCulture));
                afterHex = true;
            }
            else
            {
                if (c is '"' or '\\')
                    s.Append('\\');
                s.Append(c);
                afterHex = false;
            }
        }
        return s.Append('"').ToString();
    }

    private static object ParseValue(string raw)
    {
        var list = new List<string>();
        var s = new StringBuilder();
        bool quoted = false;
        int keep = 0;
        for (int i = 0; i < raw.Length; ++i)
        {
            char c = raw[i];
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (!quoted && c == ';')
                break;
            if (!quoted && c == ',')
            {
                list.Add(s.ToString(0, keep));
                s.Clear();
                keep = 0;
                continue;
            }
            if (!quoted && c is ' ' or '\t')
            {
                if (s.Length > 0)
                    s.Append(c);
                continue;
            }
            if (c == '\\')
            {
                if (++i == raw.Length)
                    throw new FormatException("INI 转义不完整。");
                c = raw[i];
                if (c == 'x' || c is >= '0' and <= '7')
                {
                    bool hex = c == 'x';
                    int value = hex ? 0 : c - '0';
                    while (
                        i + 1 < raw.Length
                        && (
                            hex ? char.IsAsciiHexDigit(raw[i + 1]) : raw[i + 1] is >= '0' and <= '7'
                        )
                    )
                    {
                        int digit = Convert.ToInt32(raw[++i].ToString(), hex ? 16 : 8);
                        value = (value * (hex ? 16 : 8) + digit) & 0xffff;
                    }
                    c = (char)value;
                }
                else
                    c = c switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        'a' => '\a',
                        'b' => '\b',
                        'f' => '\f',
                        'v' => '\v',
                        _ => c,
                    };
            }
            s.Append(c);
            keep = s.Length;
        }
        if (quoted)
            throw new FormatException("INI 引号不匹配。");
        list.Add(s.ToString(0, keep));
        if (list.Count > 1)
            return list.ToArray();
        return list[0].Contains('\0') ? Encoding.Unicode.GetBytes(list[0]) : list[0];
    }

    internal static Dictionary<string, object> Read(string file, bool renderSettings = false)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), true);
        while (reader.ReadLine() is { } line)
        {
            string text = line.TrimStart();
            if (text.Length == 0 || text[0] is ';' or '#')
                continue;
            if (text[0] == '[' && text.TrimEnd().EndsWith(']'))
            {
                string label = text.TrimEnd()[1..^1];
                section =
                    label.Equals("General", StringComparison.OrdinalIgnoreCase) ? ""
                    : label.Equals("%General", StringComparison.OrdinalIgnoreCase) ? "General"
                    : UnescapeKey(label);
                continue;
            }
            int eq = text.IndexOf('=');
            if (eq <= 0)
                throw new FormatException("INI 配置项格式错误。");
            string path =
                (section.Length > 0 ? section + "/" : "") + UnescapeKey(text[..eq].TrimEnd());
            if (
                path.Contains('\\')
                || path.Any(char.IsControl)
                || path.Split('/').Any(p => p.Length is 0 or > 255)
            )
                throw new FormatException("INI 配置项名称无效。");
            string raw = text[(eq + 1)..];
            while (
                (raw.Length - raw.TrimEnd('\\').Length) % 2 == 1 && reader.ReadLine() is { } next
            )
                raw = raw[..^1] + next;
            if (
                (renderSettings || !IsLegacyKeyboardSetting(path))
                && !path.StartsWith("profiles/", StringComparison.OrdinalIgnoreCase)
                && !path.Equals("settings/current_profile", StringComparison.OrdinalIgnoreCase)
            )
                result[path] = ParseValue(raw);
        }
        if (renderSettings)
        {
            if (
                result.Count == 0
                || result.Keys.Any(key =>
                    !key.StartsWith("placebo_settings/", StringComparison.OrdinalIgnoreCase)
                )
            )
                throw new FormatException("请选择原版导出的渲染设置 INI。");
        }
        else if (!result.ContainsKey("settings/this_profile") && !result.ContainsKey("version"))
            throw new FormatException("文件缺少 chiaki-ng 配置标识。");
        return result;
    }

    internal static void Write(string file, Dictionary<string, object> values)
    {
        string temp = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(file))!,
            "." + Guid.NewGuid() + ".tmp"
        );
        try
        {
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
            {
                foreach (
                    var section in values
                        .OrderBy(e => e.Key, StringComparer.Ordinal)
                        .GroupBy(e => e.Key.Contains('/') ? e.Key[..e.Key.IndexOf('/')] : "")
                )
                {
                    string label =
                        section.Key.Length == 0 ? "General"
                        : section.Key == "General" ? "%General"
                        : EscapeKey(section.Key);
                    writer.WriteLine($"[{label}]");
                    foreach (var (path, value) in section)
                    {
                        string key = EscapeKey(path[(path.IndexOf('/') + 1)..]);
                        string encoded = value switch
                        {
                            string[] strings => strings.Length == 0
                                ? "@Invalid()"
                                : string.Join(", ", strings.Select(Quote)),
                            byte[] bytes => Quote(Encoding.Unicode.GetString(bytes)),
                            _ => Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
                        };
                        writer.WriteLine(key + "=" + encoded);
                    }
                    writer.WriteLine();
                }
            }
            File.Move(temp, file, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
