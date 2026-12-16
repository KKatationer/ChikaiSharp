using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ChikaiSharp.Services;
using ChikaiSharp.Models;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class SessionOptionsDialog
{
    private static readonly string[] ActionLabels = ["每次询问", "仅断开连接", "让主机待机"];

    internal static void Edit(Window owner, Profile profile)
    {
        var s = SessionOptions.Read(profile);
        var form = new Form(owner, "会话选项", "保存", tiled: true);
        var hosts = profile.Consoles([]).Where(h => h.Registered).DistinctBy(h => h.Mac).ToList();
        string[] names = ["关闭", .. hosts.Select(h => h.DisplayName)];
        form.Section("连接与待机");
        var autoConnect = form.Choice("启动时自动连接", names, names[0]);
        autoConnect.SelectedIndex = hosts.FindIndex(h => h.Mac == profile.AutoConnectMac) + 1;
        var action = form.Choice(
            "断开连接时",
            ActionLabels,
            ActionLabels[Array.IndexOf(SessionOptions.Actions, s.Disconnect)]
        );
        string[] suspendActions = ["仅断开连接", "让主机待机"];
        var suspend = form.Choice(
            "Windows 进入睡眠时",
            suspendActions,
            suspendActions[profile.Setting("suspend_action", "nothing") == "sleep" ? 1 : 0]
        );
        form.Section("解码与网络");
        string[] decoders = ["auto", "none", .. Native.Decoders()];
        if (!decoders.Contains(s.Decoder))
            decoders = [.. decoders, s.Decoder];
        var decoder = form.Choice("FFmpeg 解码器（auto 自动，none 软件）", decoders, s.Decoder);
        var loss = form.Text(
            "向主机报告的丢包率上限（%）",
            Math.Round(s.Loss * 100).ToString(CultureInfo.CurrentCulture)
        );
        CheckBox FlagBox(string label, bool value)
        {
            var box = new CheckBox
            {
                Content = label,
                IsChecked = value,
                Margin = new Thickness(0, 8, 0, 0),
            };
            form.Add(box);
            return box;
        }
        var forceGuess = FlagBox(
            "PSN 打洞时强制猜测端口",
            SessionOptions.Flag(profile, "port_guessing_enabled", false)
        );
        var ports = form.Text(
            "PSN 端口猜测次数（0–75）",
            profile.Number("port_guessing_count", 75, 0, 75).ToString()
        );
        var sockets = form.Text(
            "PSN 端口猜测套接字数（0–500）",
            profile.Number("port_guessing_socket_count", 250, 0, 500).ToString()
        );
        var idr = FlagBox("纠错失败时请求关键帧", s.RequestIdr);
        form.Section("输入、隐私与日志");
        var mouse = FlagBox("用鼠标模拟触摸板", SessionOptions.Flag(profile, "mouse_touch_enabled", true));
        var privacy = FlagBox("直播隐私模式（隐藏主机地址）", s.PrivateList);
        var verbose = FlagBox("记录详细会话日志", SessionOptions.Flag(profile, "log_verbose", false));
        var sanitize = FlagBox("隐藏日志中的地址和会话标识", SessionOptions.Flag(profile, "log_sanitize", true));
        var logs = new Button
        {
            Content = "打开会话日志目录",
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        logs.Click += (_, _) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(SessionLog.Folder);
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(SessionLog.Folder)
                    {
                        UseShellExecute = true,
                    }
                );
            }
            catch (Exception ex)
            {
                Prompt.Show(form, ex.Message, "会话日志");
            }
        };
        form.Add(logs);
        if (
            !form.Accept(() =>
            {
                if (!int.TryParse(loss.Text, out int n) || n is < 0 or > 100)
                    return "丢包率应为 0 至 100 的整数。";
                if (!int.TryParse(ports.Text, out int p) || p is < 0 or > 75)
                    return "端口猜测次数应为 0 至 75。";
                if (!int.TryParse(sockets.Text, out int s) || s is < 0 or > 500)
                    return "套接字数量应为 0 至 500。";
                return null;
            })
        )
            return;
        profile.Set("port_guessing_enabled", forceGuess.IsChecked == true ? "true" : "false");
        profile.Set("port_guessing_count", int.Parse(ports.Text));
        profile.Set("port_guessing_socket_count", int.Parse(sockets.Text));
        profile.Set("log_verbose", verbose.IsChecked == true ? "true" : "false");
        profile.Set("log_sanitize", sanitize.IsChecked == true ? "true" : "false");
        profile.AutoConnectMac =
            autoConnect.SelectedIndex > 0 ? hosts[autoConnect.SelectedIndex - 1].Mac : "";
        profile.Set("suspend_action", suspend.SelectedIndex == 1 ? "sleep" : "nothing");
        profile.Set("disconnect_action", SessionOptions.Actions[action.SelectedIndex]);
        profile.Set("hw_decoder", (string)decoder.SelectedItem);
        profile.Set(
            "packet_loss_reported_max",
            (int.Parse(loss.Text) / 100.0).ToString("F2", CultureInfo.InvariantCulture)
        );
        profile.Set("idr_on_fec_failure", idr.IsChecked == true ? "true" : "false");
        profile.Set("mouse_touch_enabled", mouse.IsChecked == true ? "true" : "false");
        profile.Set("streamer_mode", privacy.IsChecked == true ? "true" : "false");
    }
}
