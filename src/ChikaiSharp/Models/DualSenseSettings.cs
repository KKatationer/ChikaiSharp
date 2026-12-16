using System.Globalization;

namespace ChikaiSharp.Models;

internal sealed record DualSenseSettings(bool Background, float HapticGain, float RumbleGain)
{
    internal static readonly string[] RumbleNames =
    [
        "Off",
        "Very weak",
        "Weak",
        "Normal",
        "Strong",
        "Very Strong",
    ];
    private static readonly float[] RumbleGains = [0, 0.2f, 0.5f, 1, 2, 5];

    internal static int RumbleIndex(Profile profile)
    {
        int n = Array.FindIndex(RumbleNames, s =>
            s.Equals(
                profile.Setting("rumble_haptics_intensity", "Normal"),
                StringComparison.OrdinalIgnoreCase
            )
        );
        return n < 0 ? 3 : n;
    }

    internal static DualSenseSettings Read(Profile profile)
    {
        bool valid = float.TryParse(
            profile.Setting("haptic_override", "1"),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out float gain
        );
        return new(
            SessionOptions.Flag(profile, "allow_joystick_background_events", true),
            valid && float.IsFinite(gain) ? Math.Clamp(gain, 0, 2) : 1,
            RumbleGains[RumbleIndex(profile)]
        );
    }
}
