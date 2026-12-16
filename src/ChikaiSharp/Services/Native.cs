using System.Runtime.InteropServices;
using System.Text;

namespace ChikaiSharp.Services;

internal static class Native
{
    internal const string Library = "chikai.dll";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Registration
    {
        public int Target;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] Ssid;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Bssid;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 80)]
        public byte[] ApKey;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] ApName;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] Mac;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Name;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RegKey;
        public uint KeyType;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Key;
        public uint Pin;
    }

    [DllImport(Library)]
    internal static extern int wpf_init();

    [DllImport(Library)]
    private static extern nint wpf_error(int error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void RegistrationFinished(int status, nint result);

    [DllImport(Library)]
    internal static extern void wpf_register_stop(nint handle);

    [DllImport(Library)]
    internal static extern void wpf_register_close(nint handle);

    [DllImport(Library)]
    internal static extern int wpf_register_start(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string address,
        int target,
        byte[] account,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? onlineId,
        uint pin,
        uint consolePin,
        int broadcast,
        SessionLog.LogCallback log,
        RegistrationFinished finished,
        out nint handle
    );

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OutputFound([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library)]
    private static extern void wpf_audio_devices(int capture, OutputFound found);

    [DllImport(Library)]
    private static extern void wpf_decoders(OutputFound found);

    internal static List<string> Decoders()
    {
        var names = new List<string>();
        wpf_decoders(names.Add);
        return names;
    }

    internal static List<string> AudioDevices(bool capture)
    {
        var names = new List<string>();
        wpf_audio_devices(capture ? 1 : 0, names.Add);
        return names;
    }

    internal static void Check(int error)
    {
        if (error != 0)
            throw new InvalidOperationException(
                Marshal.PtrToStringUTF8(wpf_error(error)) ?? $"Chiaki error {error}"
            );
    }

    internal static string CString(byte[] bytes)
    {
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }
}
