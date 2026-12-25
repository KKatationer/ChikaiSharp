using System.Text;

namespace ChikaiSharp.Models;

internal struct RegistrationData
{
    public int Target;
    public byte[] Ssid;
    public byte[] Bssid;
    public byte[] ApKey;
    public byte[] ApName;
    public byte[] Mac;
    public byte[] Name;
    public byte[] RegKey;
    public byte[] Key;
    public uint KeyType;
    public uint Pin;

    internal static string Text(byte[] bytes)
    {
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }
}
