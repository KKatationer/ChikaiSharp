using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ChikaiSharp.Services;

internal static class RegistryImport
{
    [DllImport("KtmW32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(
        nint attributes,
        nint uow,
        uint options,
        uint level,
        uint flags,
        uint timeout,
        string description
    );

    [DllImport("KtmW32.dll", SetLastError = true)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyTransacted(
        nint root,
        string path,
        int reserved,
        string? cls,
        int options,
        int access,
        nint security,
        out SafeRegistryHandle key,
        out int disposition,
        SafeFileHandle transaction,
        nint extended
    );

    internal static string InitializeProfilePath(string defaultPath, string legacyRoot)
    {
        using var mutex = new Mutex(false, @"Local\ChikaiSharp.ProfileMigration");
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException) { }

        try
        {
            using var current = Registry.CurrentUser.OpenSubKey(defaultPath);
            if (current != null)
                return defaultPath;

            using var legacy = Registry.CurrentUser.OpenSubKey(legacyRoot);
            using var transaction = CreateTransaction(
                0,
                0,
                0,
                0,
                0,
                0,
                "ChikaiSharp settings migration"
            );
            if (transaction.IsInvalid)
                throw new Win32Exception();

            using var target = OpenTransactionalKey(defaultPath, transaction);
            if (legacy != null)
            {
                string parent = defaultPath[..defaultPath.LastIndexOf('\\')];
                foreach (string name in legacy.GetSubKeyNames())
                {
                    string destination;
                    if (name.Equals("Chiaki", StringComparison.OrdinalIgnoreCase))
                        destination = defaultPath;
                    else if (name.StartsWith("Chiaki-", StringComparison.OrdinalIgnoreCase))
                        destination = defaultPath + name["Chiaki".Length..];
                    else if (name.Equals("pl_render_params", StringComparison.OrdinalIgnoreCase))
                        destination = parent + @"\pl_render_params";
                    else
                        continue;

                    using var source = legacy.OpenSubKey(name);
                    if (source != null)
                        CopyTree(source, destination, transaction);
                }
            }

            if (!CommitTransaction(transaction))
                throw new Win32Exception();
            return defaultPath;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void CopyTree(RegistryKey source, string path, SafeFileHandle transaction)
    {
        using var destination = OpenTransactionalKey(path, transaction);
        foreach (string name in source.GetValueNames())
        {
            object? value = source.GetValue(
                name,
                null,
                RegistryValueOptions.DoNotExpandEnvironmentNames
            );
            if (value != null)
                destination.SetValue(name, value, source.GetValueKind(name));
        }
        foreach (string name in source.GetSubKeyNames())
        {
            using var child = source.OpenSubKey(name);
            if (child != null)
                CopyTree(child, path + "\\" + name, transaction);
        }
    }

    private static RegistryKey OpenTransactionalKey(string path, SafeFileHandle transaction)
    {
        int error = RegCreateKeyTransacted(
            unchecked((nint)(int)0x80000001),
            path,
            0,
            null,
            0,
            0x2001f,
            0,
            out var handle,
            out _,
            transaction,
            0
        );
        if (error != 0)
            throw new Win32Exception(error);
        return RegistryKey.FromHandle(handle);
    }

    internal static void Replace(
        string root,
        Dictionary<string, object> previous,
        Dictionary<string, object> imported
    )
    {
        using var transaction = CreateTransaction(0, 0, 0, 0, 0, 0, "ChikaiSharp profile import");
        if (transaction.IsInvalid)
            throw new Win32Exception();
        foreach (
            var group in previous
                .Keys.Union(imported.Keys, StringComparer.OrdinalIgnoreCase)
                .GroupBy(
                    path => path.Contains('/') ? path[..path.LastIndexOf('/')] : "",
                    StringComparer.OrdinalIgnoreCase
                )
        )
        {
            string subkey =
                group.Key.Length == 0 ? root : root + "\\" + group.Key.Replace('/', '\\');
            using var key = OpenTransactionalKey(subkey, transaction);
            foreach (var path in group)
            {
                string name = path[(path.LastIndexOf('/') + 1)..];
                if (imported.TryGetValue(path, out var value))
                    key.SetValue(name, value);
                else
                    key.DeleteValue(name, false);
            }
        }
        if (!CommitTransaction(transaction))
            throw new Win32Exception();
    }
}
