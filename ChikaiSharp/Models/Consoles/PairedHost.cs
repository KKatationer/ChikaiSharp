using System.Text;

namespace ChikaiSharp.Models;

internal sealed record PairedHost(
    int Target,
    string Name,
    byte[] Mac,
    byte[] RegKey,
    byte[] Key,
    uint KeyType,
    string Pin,
    string Ssid,
    string Bssid,
    string ApKey,
    string ApName)
{
    internal bool Ps5 => Target >= 1000000;

    internal static string RegistrationKeyText(byte[] key)
    {
        int end = Array.IndexOf(key, (byte)0);
        return Encoding.UTF8.GetString(key, 0, end < 0 ? key.Length : end);
    }
}
