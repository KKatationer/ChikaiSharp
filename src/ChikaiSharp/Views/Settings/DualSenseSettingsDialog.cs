using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ChikaiSharp.Models;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class DualSenseSettingsDialog
{
    internal static void Edit(Window owner, Profile profile)
    {
        var form = new Form(owner, "DualSense 手柄设置", "保存");
        var settings = DualSenseSettings.Read(profile);
        var background = new CheckBox
        {
            Content = "窗口在后台时接收手柄输入",
            IsChecked = settings.Background,
        };
        form.Add(background);
        var gain = form.Choice(
            "USB 触觉强度（%，100 使用主机设置）",
            Enumerable.Range(0, 21).Select(i => i * 10),
            (int)Math.Round(settings.HapticGain * 10) * 10
        );
        string[] levels = ["关闭", "很弱", "弱", "正常", "强", "很强"];
        var rumble = form.Choice(
            "无触觉音频设备时的模拟振动",
            levels,
            levels[DualSenseSettings.RumbleIndex(profile)]
        );
        if (!form.Accept())
            return;
        var values = new Dictionary<string, object>
        {
            ["settings/allow_joystick_background_events"] =
                background.IsChecked == true ? "true" : "false",
            ["settings/rumble_haptics_intensity"] = DualSenseSettings.RumbleNames[rumble.SelectedIndex],
            ["settings/haptic_override"] = ((int)gain.SelectedItem / 100.0).ToString(
                CultureInfo.InvariantCulture
            ),
        };
        profile.WriteSettings(values);
    }
}
