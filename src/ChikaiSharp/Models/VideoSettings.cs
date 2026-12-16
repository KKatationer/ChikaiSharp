namespace ChikaiSharp.Models;

internal record VideoSettings(string Resolution, int FPS, int Rate, string Codec)
{
    internal static readonly string[] Resolutions = ["360p", "540p", "720p", "1080p"];

    internal static VideoSettings Read(Profile profile, string context)
    {
        bool ps5 = context.EndsWith("ps5");
        string resolution = profile.Setting(
            "resolution_" + context,
            context == "local_ps5" ? "1080p" : "720p"
        );
        if (!Resolutions.Contains(resolution))
            resolution = "720p";
        int fps = profile.Setting("fps_" + context, "60") == "30" ? 30 : 60;
        int.TryParse(profile.Setting("bitrate_" + context, "0"), out var rate);
        return new(
            resolution,
            fps,
            rate,
            profile.Setting(ps5 ? "codec_" + context : "codec_ps4", ps5 ? "h265" : "h264")
        );
    }
}
