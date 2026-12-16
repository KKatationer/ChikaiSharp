using System.Windows;
using System.Windows.Controls;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.Views.Controls;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class RenderSettings
{
    private static Dictionary<string, string> ParseOptions(string text)
    {
        var options = new Dictionary<string, string>();

        foreach (
            string line in text.Split(
                '\n',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            int eq = line.IndexOf('=');
            if (eq <= 0 || eq == line.Length - 1)
                throw new FormatException("参数格式应为 名称=值。");
            string key = line[..eq].Trim(),
                value = line[(eq + 1)..].Trim();
            if (
                key.Length == 0
                || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')
                || key == "version"
                || !options.TryAdd(key, value)
            )
                throw new FormatException("参数名称无效或重复。");
            if (HdrSurface.wpf_render_option(0, key, value) == 0)
                throw new FormatException($"libplacebo 无法识别 {key}={value}，请检查名称或取值。");
        }
        return options;
    }

    internal static string ImportOptions(string path)
    {
        var entries = QtSettingsFile.Read(path, renderSettings: true);
        var lines = new List<string>();
        foreach (var (pathKey, raw) in entries)
        {
            string key = pathKey["placebo_settings/".Length..];
            if (key == "version")
                continue;
            if (raw is not string value || value.Contains('\n') || value.Contains('\r'))
                throw new FormatException("渲染参数值无效。");
            lines.Add(key + "=" + value);
        }
        string text = string.Join(Environment.NewLine, lines);
        ParseOptions(text);
        return text;
    }

    internal static void ExportOptions(string path, string text)
    {
        var values = ParseOptions(text)
            .ToDictionary(e => "placebo_settings/" + e.Key, e => (object)e.Value);
        values["placebo_settings/version"] = "0";
        QtSettingsFile.Write(path, values);
    }

    internal static readonly string[] Presets =
    [
        "fast",
        "default",
        "high_quality",
        "high_quality_spatial",
        "high_quality_advanced_spatial",
        "custom",
    ];
    internal static readonly string[] Labels =
    [
        "快速",
        "标准",
        "高质量",
        "高质量 + 空间缩放",
        "高质量 + 高级空间缩放",
        "自定义",
    ];

    internal static void Edit(Window owner, Profile profile)
    {
        var form = new Form(owner, "视频渲染设置", "保存", tiled: true);
        int index = Array.IndexOf(Presets, profile.Setting("placebo_preset", "high_quality"));
        form.Section("画质预设");
        var preset = form.Choice("libplacebo 画质预设", Labels, Labels[index < 0 ? 2 : index]);
        string[] primaries =
        [
            "自动",
            "BT.601 NTSC",
            "BT.601 PAL",
            "BT.709",
            "BT.470 M",
            "EBU 3213",
            "BT.2020",
            "Apple RGB",
            "Adobe RGB",
            "ProPhoto RGB",
            "CIE 1931",
            "DCI-P3",
            "Display P3",
            "Panasonic V-Gamut",
            "Sony S-Gamut",
            "Film C",
            "ACES AP0",
            "ACES AP1",
        ];
        string[] transfers =
        [
            "自动",
            "BT.1886",
            "sRGB",
            "线性",
            "Gamma 1.8",
            "Gamma 2.0",
            "Gamma 2.2",
            "Gamma 2.4",
            "Gamma 2.6",
            "Gamma 2.8",
            "ProPhoto RGB",
            "ST 428",
            "PQ",
            "HLG",
            "V-Log",
            "S-Log1",
            "S-Log2",
        ];
        form.Section("显示器色彩与亮度");
        var prim = form.Choice(
            "目标色域",
            primaries,
            primaries[profile.Number("display_target_prim", 0, 0, primaries.Length - 1)]
        );
        var trc = form.Choice(
            "目标传递曲线",
            transfers,
            transfers[profile.Number("display_target_trc", 0, 0, transfers.Length - 1)]
        );
        var peak = form.Text(
            "峰值亮度（尼特，0 自动）",
            profile.Number("display_target_peak", 0, 0, 10000).ToString()
        );
        var contrast = form.Text(
            "对比度（0 自动，-1 无限）",
            profile.Number("display_target_contrast", 0, -1, 1000000).ToString()
        );
        form.Section("自定义渲染参数");
        var options = profile.RenderOptions();
        var editor = form.Text(
            "自定义 libplacebo 参数（每行一项，格式为 名称=值）",
            string.Join(
                Environment.NewLine,
                options.OrderBy(e => e.Key).Select(e => e.Key + "=" + e.Value)
            ),
            fullWidth: true
        );
        editor.AcceptsReturn = true;
        editor.Height = 180;
        editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var mapping = new Button { Content = "色域与 HDR 色调映射…" };
        var filters = new Button { Content = "缩放、滤镜与颜色调整…" };
        form.Add(filters);
        form.Add(mapping);
        editor.IsEnabled = mapping.IsEnabled = filters.IsEnabled = preset.SelectedIndex == 5;
        preset.SelectionChanged += (_, _) =>
            editor.IsEnabled = mapping.IsEnabled = filters.IsEnabled = preset.SelectedIndex == 5;
        void EditOptions(bool editFilters)
        {
            try
            {
                var draft = ParseOptions(editor.Text);
                if (
                    editFilters
                        ? ColorMapping.EditFilters(form, draft)
                        : ColorMapping.Edit(form, draft)
                )
                    editor.Text = string.Join(
                        Environment.NewLine,
                        draft.Select(e => e.Key + "=" + e.Value)
                    );
            }
            catch (FormatException ex)
            {
                Prompt.Show(form, ex.Message, "自定义参数");
            }
        }
        filters.Click += (_, _) => EditOptions(true);
        mapping.Click += (_, _) => EditOptions(false);
        var docs = new Button { Content = "libplacebo 参数文档…" };
        form.Add(docs);
        docs.Click += (_, _) =>
        {
            try
            {
                using var browser = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("https://libplacebo.org/options/")
                    {
                        UseShellExecute = true,
                    }
                );
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Prompt.Show(form, ex.Message, "打开文档");
            }
        };
        var files = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var import = new Button { Content = "导入渲染 INI…" };
        var export = new Button { Content = "导出渲染 INI…" };
        files.Children.Add(import);
        files.Children.Add(export);
        form.Add(files);
        import.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "渲染设置 (*.ini)|*.ini" };
            if (dialog.ShowDialog(form) != true)
                return;
            try
            {
                editor.Text = ImportOptions(dialog.FileName);
                preset.SelectedIndex = 5;
            }
            catch (Exception ex)
            {
                Prompt.Show(form, ex.Message, "导入渲染设置");
            }
        };
        export.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "渲染设置 (*.ini)|*.ini",
                FileName = "ChikaiSharp-placebo.ini",
            };
            if (dialog.ShowDialog(form) != true)
                return;
            try
            {
                ExportOptions(dialog.FileName, editor.Text);
            }
            catch (Exception ex)
            {
                Prompt.Show(form, ex.Message, "导出渲染设置");
            }
        };
        if (
            !form.Accept(() =>
            {
                if (!int.TryParse(peak.Text, out int n) || !(n == 0 || n is >= 10 and <= 10000))
                    return "峰值亮度应为 0 或 10–10000 尼特。";
                if (
                    !int.TryParse(contrast.Text, out int c)
                    || !(c is -1 or 0 || c is >= 10 and <= 1000000)
                )
                    return "对比度应为 -1、0 或 10–1000000。";
                if (!editor.IsEnabled)
                    return null;
                try
                {
                    options = ParseOptions(editor.Text);
                }
                catch (FormatException ex)
                {
                    return ex.Message;
                }
                return null;
            })
        )
            return;
        if (editor.IsEnabled)
            profile.SetRenderOptions(options);
        profile.WriteSettings(
            new()
            {
                ["settings/placebo_preset"] = Presets[preset.SelectedIndex],
                ["settings/display_target_prim"] = prim.SelectedIndex,
                ["settings/display_target_trc"] = trc.SelectedIndex,
                ["settings/display_target_peak"] = int.Parse(peak.Text),
                ["settings/display_target_contrast"] = int.Parse(contrast.Text),
            }
        );
    }
}
