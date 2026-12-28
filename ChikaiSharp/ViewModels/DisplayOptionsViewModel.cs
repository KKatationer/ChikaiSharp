using ChikaiSharp.Models;

namespace ChikaiSharp.ViewModels;

internal sealed class DisplayOptionsViewModel
{
    private static readonly string[] WindowTypes =
    [
        "Windowed",
        "Fullscreen",
    ];

    public IReadOnlyList<string> Modes
    {
        get;
    } =
    ["窗口", "全屏"];

    public int Mode
    {
        get;
        set;
    }

    public bool FullscreenDoubleClick
    {
        get; set;
    }
    public bool HideCursor
    {
        get; set;
    }
    public bool Vsync
    {
        get; set;
    }
    public bool ShowStats
    {
        get; set;
    }
    public string LossThreshold
    {
        get; set;
    }

    public DisplayOptionsViewModel(Profile profile)
    {
        int mode = Array.IndexOf(WindowTypes, profile.Setting("window_type", "Windowed"));
        Mode = Math.Max(0, mode);
        FullscreenDoubleClick = SessionOptions.Flag(profile, "fullscreen_doubleclick", false);
        HideCursor = SessionOptions.Flag(profile, "hide_cursor", true);
        Vsync = SessionOptions.Flag(profile, "vsync", false);
        ShowStats = SessionOptions.Flag(profile, "show_stream_stats", false);
        LossThreshold = profile.Number("wifi_dropped_notif_percent", 3, 0, 100).ToString();
    }

    public string? Validate()
    {
        return int.TryParse(LossThreshold, out int loss) && loss is >= 0 and <= 100
            ? null
            : "丢包率范围为 0–100。";
    }

    public void Save(Profile profile)
    {
        var values = new Dictionary<string, object>
        {
            ["settings/window_type"] = WindowTypes[Mode],
            ["settings/fullscreen_doubleclick"] = FullscreenDoubleClick ? "true" : "false",
            ["settings/hide_cursor"] = HideCursor ? "true" : "false",
            ["settings/vsync"] = Vsync ? "true" : "false",
            ["settings/show_stream_stats"] = ShowStats ? "true" : "false",
            ["settings/wifi_dropped_notif_percent"] = int.Parse(LossThreshold),
        };
        profile.WriteSettings(values);
    }
}
