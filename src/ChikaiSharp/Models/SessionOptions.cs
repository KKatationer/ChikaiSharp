using System.Globalization;

namespace ChikaiSharp.Models;

internal record SessionOptions(
    string Disconnect,
    string Decoder,
    bool PrivateList,
    bool RequestIdr,
    float Loss
)
{
    internal static readonly string[] Actions = ["ask", "nothing", "sleep"];

    internal static bool Flag(Profile p, string key, bool fallback)
    {
        string value = p.Setting(key, fallback ? "true" : "false");
        return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    internal static SessionOptions Read(Profile p)
    {
        var lossText = p.Setting("packet_loss_reported_max", p.Setting("packet_loss_max", "0.05"));
        float loss =
            float.TryParse(lossText, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && float.IsFinite(n)
                ? Math.Clamp(n, 0, 1)
                : 0.05f;
        var action = p.Setting("disconnect_action", "ask");
        return new(
            Actions.Contains(action) ? action : "ask",
            p.Setting("hw_decoder", "auto"),
            Flag(p, "streamer_mode", false),
            Flag(p, "idr_on_fec_failure", false),
            loss
        );
    }
}
