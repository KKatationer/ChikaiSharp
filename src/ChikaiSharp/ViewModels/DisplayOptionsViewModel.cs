using ChikaiSharp.Services;
using ChikaiSharp.Models;

namespace ChikaiSharp.ViewModels;

internal sealed class DisplayOptionsViewModel : ObservableObject
{
    private static readonly string[] WindowTypes =
    [
        "Selected Resolution",
        "Custom Resolution",
        "Adjust Manually",
        "Fullscreen",
        "Zoom",
        "Stretch",
    ];

    public IReadOnlyList<string> Modes { get; } =
        ["按串流分辨率", "自定义尺寸", "手动调整", "等比全屏", "缩放全屏", "拉伸全屏"];
    public IReadOnlyList<string> Mixers { get; } = ["none", "oversample", "hermite", "linear", "cubic"];

    public int Mode
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                Notify(nameof(CustomSize));
        }
    }

    public bool CustomSize => Mode == 1;
    public string Width { get; set; }
    public string Height { get; set; }
    public bool FullscreenDoubleClick { get; set; }
    public bool HideCursor { get; set; }
    public bool ZeroCopy { get; set; }

    public bool UseQueue
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string Mixer { get; set; }
    public bool Vsync { get; set; }
    public bool ShowStats { get; set; }
    public string LossThreshold { get; set; }

    public DisplayOptionsViewModel(Profile profile)
    {
        int mode = Array.IndexOf(WindowTypes, profile.Setting("window_type", "Fullscreen"));
        Mode = mode < 0 ? 3 : mode;
        Width = profile.Number("custom_resolution_width", 1920, 1, 9999).ToString();
        Height = profile.Number("custom_resolution_length", 1080, 1, 9999).ToString();
        FullscreenDoubleClick = SessionOptions.Flag(profile, "fullscreen_doubleclick", false);
        HideCursor = SessionOptions.Flag(profile, "hide_cursor", true);
        ZeroCopy = SessionOptions.Flag(profile, "use_zero_copy", true);
        UseQueue = !SessionOptions.Flag(profile, "direct_frame_mapping", true);
        string mixer = profile.Setting("placebo_frame_mixer", "none");
        Mixer = Mixers.Contains(mixer) ? mixer : Mixers[0];
        Vsync = SessionOptions.Flag(profile, "vsync", false);
        ShowStats = SessionOptions.Flag(profile, "show_stream_stats", false);
        LossThreshold = profile.Number("wifi_dropped_notif_percent", 3, 0, 100).ToString();
    }

    public string? Validate()
    {
        if (CustomSize && (!ValidDimension(Width) || !ValidDimension(Height)))
            return "宽高范围为 1–9999。";

        return int.TryParse(LossThreshold, out int loss) && loss is >= 0 and <= 100
            ? null
            : "丢包率范围为 0–100。";
    }

    private static bool ValidDimension(string value) =>
        int.TryParse(value, out int size) && size is >= 1 and <= 9999;

    public void Save(Profile profile)
    {
        var values = new Dictionary<string, object>
        {
            ["settings/window_type"] = WindowTypes[Mode],
            ["settings/fullscreen_doubleclick"] = FullscreenDoubleClick ? "true" : "false",
            ["settings/hide_cursor"] = HideCursor ? "true" : "false",
            ["settings/use_zero_copy"] = ZeroCopy ? "true" : "false",
            ["settings/direct_frame_mapping"] = UseQueue ? "false" : "true",
            ["settings/placebo_frame_mixer"] = Mixer,
            ["settings/vsync"] = Vsync ? "true" : "false",
            ["settings/show_stream_stats"] = ShowStats ? "true" : "false",
            ["settings/wifi_dropped_notif_percent"] = int.Parse(LossThreshold),
        };
        if (CustomSize)
        {
            values["settings/custom_resolution_width"] = int.Parse(Width);
            values["settings/custom_resolution_length"] = int.Parse(Height);
        }
        profile.WriteSettings(values);
    }
}
