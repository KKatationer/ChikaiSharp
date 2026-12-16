using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ChikaiSharp.Views.Controls;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class ColorMapping
{
    internal static bool Edit(Window owner, Dictionary<string, string> options) =>
        EditOptions(owner, options, false);

    internal static bool EditFilters(Window owner, Dictionary<string, string> options) =>
        EditOptions(owner, options, true);

    private static bool EditOptions(Window owner, Dictionary<string, string> options, bool filters)
    {
        var form = new Form(
            owner,
            filters ? "缩放、滤镜与颜色调整" : "色域与 HDR 色调映射",
            "应用到自定义参数",
            tiled: true
        );
        var changes = new Dictionary<string, string>();
        var culture = CultureInfo.InvariantCulture;

        ComboBox Choice(string key, string label, string fallback, string[] items)
        {
            string initial = options.GetValueOrDefault(key, fallback);
            if (!items.Contains(initial))
                items = [.. items, initial];
            var box = form.Choice(label + "（默认 " + fallback + "）", items, initial);
            box.SelectionChanged += (_, _) => changes[key] = (string)box.SelectedItem;
            return box;
        }

        void Number(
            string key,
            string label,
            double min,
            double max,
            double step,
            double fallback,
            ComboBox? selector = null,
            params string[] functions
        )
        {
            string format =
                step == 1 ? "0"
                : step == 0.1 ? "0.0"
                : step == 0.001 ? "0.000"
                : "0.00";
            string Display(double value) => value.ToString(format, culture);
            var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var caption = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                TickFrequency = step,
                SmallChange = step,
                IsSnapToTickEnabled = true,
            };
            string initial = options.GetValueOrDefault(key, Display(fallback));
            slider.Value =
                double.TryParse(initial, NumberStyles.Float, culture, out double v)
                && double.IsFinite(v)
                    ? v
                    : fallback;
            void Caption(string value) =>
                caption.Text = $"{label}　{value}（默认 {Display(fallback)}）";
            Caption(initial);
            AutomationProperties.SetName(slider, label);
            slider.ValueChanged += (_, _) =>
            {
                changes[key] = Display(slider.Value);
                Caption(changes[key]);
            };
            panel.Children.Add(caption);
            panel.Children.Add(slider);
            form.Add(panel);
            if (selector != null)
            {
                void Update() =>
                    panel.Visibility = functions.Contains(selector.SelectedItem as string)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                selector.SelectionChanged += (_, _) => Update();
                Update();
            }
        }

        void Toggle(string key, string label, string fallback = "no")
        {
            var box = new CheckBox
            {
                Content = label,
                Margin = new Thickness(0, 6, 0, 0),
                IsChecked = options.GetValueOrDefault(key, fallback) is "yes" or "true" or "1",
            };
            box.Click += (_, _) => changes[key] = box.IsChecked == true ? "yes" : "no";
            form.Add(box);
        }

        const string custom = "自定义";
        void Preset(string key, string label, params string[] presets) =>
            Choice(key, label, custom, [custom, .. presets]);

        if (filters)
        {
            form.Section("缩放与去隔行");
            string[] up =
            [
                "none",
                "nearest",
                "bilinear",
                "oversample",
                "bicubic",
                "gaussian",
                "catmull_rom",
                "lanczos",
                "ewa_lanczos",
                "ewa_lanczossharp",
                "ewa_lanczos4sharpest",
            ];
            string[] down =
            [
                "none",
                "box",
                "hermite",
                "bilinear",
                "bicubic",
                "gaussian",
                "catmull_rom",
                "mitchell",
                "lanczos",
            ];
            Choice(
                "upscaler",
                "升采样器",
                "ewa_lanczossharp",
                [.. up, "fsr", "fsrcnnx_x2_8_0_4_1", "fsrcnnx_x2_16_0_4_1"]
            );
            Choice("plane_upscaler", "分面升采样器", "none", up);
            Choice("downscaler", "降采样器", "hermite", down);
            Choice("plane_downscaler", "分面降采样器", "none", down);
            Number("antiringing_strength", "抗振铃强度", 0, 1, 0.01, 0);
            Toggle("deinterlace", "去隔行");
            Choice("deinterlace_preset", "去隔行预设", "default", ["default"]);
            Choice("deinterlace_algo", "去隔行算法", "yadif", ["weave", "bob", "yadif", "bwdif"]);
            Toggle("deinterlace_skip_spatial", "去隔行时跳过空间检查");
            form.Section("去色带与曲线");
            Toggle("deband", "去色带", "yes");
            Preset("deband_preset", "去色带预设", "default");
            Number("deband_iterations", "迭代次数", 0, 16, 1, 1);
            Number("deband_threshold", "去色带阈值", 0, 1000, 0.1, 3);
            Number("deband_radius", "去色带半径", 0, 1000, 0.1, 16);
            Number("deband_grain", "颗粒强度", 0, 1000, 0.1, 4);
            Toggle("sigmoid", "Sigmoid 缩放", "yes");
            Preset("sigmoid_preset", "Sigmoid 预设", "default");
            Number("sigmoid_center", "曲线中心", 0, 1, 0.01, 0.75);
            Number("sigmoid_slope", "曲线斜率", 1, 20, 0.1, 6.5);
            form.Section("颜色调整");
            Toggle("color_adjustment", "颜色调整", "yes");
            Preset("color_adjustment_preset", "颜色调整预设", "neutral");
            Number("brightness", "亮度", -1, 1, 0.01, 0);
            Number("contrast", "对比度", 0, 100, 0.1, 1);
            Number("saturation", "饱和度", 0, 100, 0.1, 1);
            Number("hue", "色相", 0, 6.28, 0.01, 0);
            Number("gamma", "伽马", 0, 100, 0.1, 1);
            Number("temperature", "色温", -1.143, 5.285, 0.001, 0);
            form.Section("亮度检测");
            Toggle("peak_detect", "峰值检测", "yes");
            Preset("peak_detect_preset", "峰值检测预设", "default", "high_quality");
            Number("peak_smoothing_period", "峰值平滑周期", 0, 1000, 0.1, 20);
            Number("scene_threshold_low", "场景检测低阈值", 0, 100, 0.1, 1);
            Number("scene_threshold_high", "场景检测高阈值", 0, 100, 0.1, 3);
            Number("peak_percentile", "峰值百分位", 0, 100, 0.001, 100);
            Number("black_cutoff", "黑色截止值", 0, 100, 0.1, 1);
            Toggle("allow_delayed_peak", "允许延迟峰值检测");
        }
        else
        {
            form.Section("色域映射");
            Toggle("color_map", "色彩映射", "yes");
            Preset("color_map_preset", "色彩映射预设", "default", "high_quality");
            var gamut = Choice(
                "gamut_mapping",
                "色域映射算法",
                "perceptual",
                [
                    "clip",
                    "perceptual",
                    "softclip",
                    "relative",
                    "saturation",
                    "absolute",
                    "desaturate",
                    "darken",
                    "highlight",
                    "linear",
                ]
            );
            Number("perceptual_deadzone", "感知死区", 0, 1, 0.01, 0.30, gamut, "perceptual");
            Number("perceptual_strength", "感知强度", 0, 1, 0.01, 0.80, gamut, "perceptual");
            Number(
                "colorimetric_gamma",
                "色度伽马",
                0,
                10,
                0.01,
                1.80,
                gamut,
                "relative",
                "absolute",
                "darken"
            );
            Number(
                "softclip_knee",
                "软裁切拐点",
                0,
                1,
                0.01,
                0.70,
                gamut,
                "perceptual",
                "softclip"
            );
            Number("softclip_desat", "软裁切去饱和", 0, 1, 0.01, 0.35, gamut, "softclip");
            Number("lut3d_size_I", "3D LUT 亮度采样数", 0, 1024, 1, 48);
            Number("lut3d_size_C", "3D LUT 彩度采样数", 0, 1024, 1, 32);
            Number("lut3d_size_h", "3D LUT 色相采样数", 0, 1024, 1, 256);
            Toggle("lut3d_tricubic", "3D LUT 三次插值");
            Toggle("gamut_expansion", "允许色域扩展");

            form.Section("HDR 色调映射");
            var tone = Choice(
                "tone_mapping",
                "色调映射曲线",
                "spline",
                [
                    "clip",
                    "spline",
                    "st2094-40",
                    "st2094-10",
                    "bt2390",
                    "bt2446a",
                    "reinhard",
                    "mobius",
                    "hable",
                    "gamma",
                    "linear",
                    "linearlight",
                ]
            );
            Number(
                "knee_adaptation",
                "拐点自适应",
                0,
                1,
                0.01,
                0.40,
                tone,
                "spline",
                "st2094-40",
                "st2094-10"
            );
            Number(
                "knee_minimum",
                "最小拐点",
                0,
                0.50,
                0.01,
                0.10,
                tone,
                "spline",
                "st2094-40",
                "st2094-10"
            );
            Number(
                "knee_maximum",
                "最大拐点",
                0.50,
                1,
                0.01,
                0.80,
                tone,
                "spline",
                "st2094-40",
                "st2094-10"
            );
            Number("knee_default", "默认拐点", 0, 1, 0.01, 0.40);
            Number("knee_offset", "拐点偏移", 0.50, 2, 0.01, 1, tone, "bt2390");
            Number("slope_tuning", "斜率调节", 0, 10, 0.1, 1.5, tone, "spline");
            Number("slope_offset", "斜率偏移", 0, 1, 0.01, 0.20, tone, "spline");
            Number("spline_contrast", "样条对比度", 0, 1.50, 0.01, 0.50, tone, "spline");
            Number("reinhard_contrast", "Reinhard 对比度", 0, 1, 0.01, 0.50, tone, "reinhard");
            Number("linear_knee", "线性拐点", 0, 1, 0.01, 0.30, tone, "mobius", "gamma");
            Number("exposure", "曝光", 0, 10, 0.1, 1, tone, "linear", "linearlight");
            Toggle("inverse_tone_mapping", "反向色调映射");
            Choice(
                "tone_map_metadata",
                "色调映射元数据",
                "any",
                ["any", "none", "hdr10", "hdr10plus", "cie_y"]
            );
            Number("tone_lut_size", "色调 LUT 采样数", 0, 4096, 1, 256);
            Number("contrast_recovery", "对比度恢复", 0, 2, 0.01, 0);
            Number("contrast_smoothness", "对比度平滑", 1, 32, 0.1, 3.5);
        }
        if (
            !form.Accept(() =>
            {
                foreach (var (key, value) in changes)
                    if (value != custom && HdrSurface.wpf_render_option(0, key, value) == 0)
                        return $"libplacebo 无法应用 {key}={value}。";
                return null;
            })
        )
            return false;
        foreach (var (key, value) in changes)
        {
            if (value == custom)
                options.Remove(key);
            else
                options[key] = value;
        }
        return true;
    }
}
