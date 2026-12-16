using System.Windows;
using System.Windows.Controls;
using ChikaiSharp.Services;
using ChikaiSharp.Models;
using ChikaiSharp.Views.Controls;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class VideoSettingsDialog
{
    private sealed record OutputDevice(string Name, string Label)
    {
        public override string ToString() => Label;
    }

    internal static void Edit(Window owner, Profile profile)
    {
        var form = new Form(owner, "串流设置", "保存", tiled: true);
        string[] contexts = ["local_ps5", "remote_ps5", "local_ps4", "remote_ps4"];
        form.Section("串流画面");
        var mode = form.Choice(
            "串流配置",
            ["PS5 · 局域网", "PS5 · 远程", "PS4 · 局域网", "PS4 · 远程"],
            "PS5 · 局域网"
        );
        string[] tracks = ["音频和视频", "仅视频", "仅音频", "关闭音频和视频"];
        var track = form.Choice(
            "串流内容",
            tracks,
            tracks[profile.Number("audio_video_disabled", 0, 0, 3)]
        );
        var resolution = form.Choice("分辨率", VideoSettings.Resolutions, "1080p");
        var fps = form.Choice("帧率", ["30", "60"], "60");
        var rate = form.Text("码率（kbit/s，0 为自动）");
        var codec = form.Choice("编码", ["h264", "h265", "h265_hdr"], "h265");
        List<OutputDevice> Devices(bool capture, string preferred)
        {
            var devices = new List<OutputDevice> { new("", "系统默认") };
            devices.AddRange(
                Native.AudioDevices(capture).Distinct().Select(name => new OutputDevice(name, name))
            );
            var selected = devices.Find(device => device.Name == preferred);
            if (selected == null)
            {
                selected = new OutputDevice(preferred, $"{preferred}（当前不可用）");
                devices.Add(selected);
            }
            return devices;
        }
        ComboBox AudioDevice(string label, bool capture, string preferred)
        {
            var devices = Devices(capture, preferred);
            return form.Choice(label, devices, devices.First(d => d.Name == preferred));
        }
        form.Section("音频设备");
        var output = AudioDevice("音频输出设备", false, profile.AudioOutputDevice);
        var input = AudioDevice("麦克风", true, profile.Setting("audio_in_device", ""));
        int bufferBytes = profile.Number("audio_buffer_size", 9600, 1, 19200);
        var buffer = form.Choice(
            "音频缓冲（毫秒）",
            Enumerable.Range(1, 10).Select(i => i * 10),
            Math.Clamp((int)Math.Round(bufferBytes / 1920.0), 1, 10) * 10
        );
        var refresh = new Button { Content = "刷新音频设备" };
        form.Add(refresh);
        refresh.Click += (_, _) =>
        {
            foreach (var (box, capture) in new[] { (output, false), (input, true) })
            {
                var name = ((OutputDevice)box.SelectedItem).Name;
                var devices = Devices(capture, name);
                box.ItemsSource = devices;
                box.SelectedItem = devices.First(d => d.Name == name);
            }
        };
        form.Section("麦克风处理");
        var startMic = new CheckBox
        {
            Content = "串流开始时开启麦克风",
            Margin = new Thickness(0, 8, 0, 0),
            IsChecked = profile
                .Setting("start_mic_unmuted", "false")
                .Equals("true", StringComparison.OrdinalIgnoreCase),
        };
        form.Add(startMic);
        var speech = new CheckBox
        {
            Content = "麦克风降噪与回声消除",
            IsChecked = SessionOptions.Flag(profile, "enable_speech_processing", false),
        };
        form.Add(speech);
        var levels = Enumerable.Range(0, 61);
        var noise = form.Choice(
            "噪声抑制（dB）",
            levels,
            profile.Number("noise_suppress_level", 6, 0, 60)
        );
        var echo = form.Choice(
            "回声抑制（dB）",
            levels,
            profile.Number("echo_suppress_level", 30, 0, 60)
        );
        void UpdateSpeech() => noise.IsEnabled = echo.IsEnabled = speech.IsChecked == true;
        speech.Checked += (_, _) => UpdateSpeech();
        speech.Unchecked += (_, _) => UpdateSpeech();
        UpdateSpeech();
        var volume = new PlaybackVolume
        {
            Value = profile.PlaybackVolume,
            Margin = new Thickness(0, 8, 0, 0),
        };
        form.Add(volume);
        var drafts = new Dictionary<string, string>();
        int active = mode.SelectedIndex;
        bool loading = false;
        string CodecKey(string context) =>
            context.EndsWith("ps5") ? "codec_" + context : "codec_ps4";
        void Remember()
        {
            string context = contexts[active];
            drafts["resolution_" + context] = (string)resolution.SelectedItem;
            drafts["fps_" + context] = (string)fps.SelectedItem;
            drafts["bitrate_" + context] = rate.Text;
            if (codec.SelectedItem is string value)
                drafts[CodecKey(context)] = value;
        }
        void Load()
        {
            loading = true;
            string context = contexts[active];
            var options = VideoSettings.Read(profile, context);
            resolution.SelectedItem = drafts.GetValueOrDefault(
                "resolution_" + context,
                options.Resolution
            );
            fps.SelectedItem = drafts.GetValueOrDefault("fps_" + context, options.FPS.ToString());
            rate.Text = drafts.GetValueOrDefault("bitrate_" + context, options.Rate.ToString());
            codec.SelectedItem = drafts.GetValueOrDefault(CodecKey(context), options.Codec);
            loading = false;
        }
        Load();
        mode.SelectionChanged += (_, _) =>
        {
            Remember();
            active = mode.SelectedIndex;
            Load();
        };
        resolution.SelectionChanged += (_, _) =>
        {
            if (!loading)
                rate.Text = "0";
        };
        if (
            !form.Accept(() =>
            {
                Remember();
                for (int i = 0; i < contexts.Length; i++)
                {
                    if (
                        drafts.TryGetValue("bitrate_" + contexts[i], out var raw)
                        && (!int.TryParse(raw, out int n) || n < 0)
                    )
                    {
                        mode.SelectedIndex = i;
                        rate.Focus();
                        return "请输入非负整数码率。";
                    }
                }
                return null;
            })
        )
            return;
        var values = new Dictionary<string, object>
        {
            ["settings/enable_speech_processing"] = speech.IsChecked == true ? "true" : "false",
            ["settings/noise_suppress_level"] = (int)noise.SelectedItem,
            ["settings/echo_suppress_level"] = (int)echo.SelectedItem,
            ["settings/audio_in_device"] = ((OutputDevice)input.SelectedItem).Name,
            ["settings/start_mic_unmuted"] = startMic.IsChecked == true ? "true" : "false",
            ["settings/audio_video_disabled"] = track.SelectedIndex,
            ["settings/audio_buffer_size"] = (int)buffer.SelectedItem * 192,
            ["settings/audio_out_device"] = ((OutputDevice)output.SelectedItem).Name,
            ["settings/audio_volume"] = volume.Value,
        };
        foreach (var (key, value) in drafts)
            values["settings/" + key] =
                key.StartsWith("fps_") || key.StartsWith("bitrate_") ? int.Parse(value) : value;
        profile.WriteSettings(values);
    }
}
