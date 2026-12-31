using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal static class NativeOpus
{
    internal const string Library = "libopus.dll";

    internal const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.ApplicationDirectory;

    internal static void CheckExport(string name)
    {
        nint library = NativeLibrary.Load(Library, typeof(NativeOpus).Assembly, Search);
        try
        {
            _ = NativeLibrary.GetExport(library, name);
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}