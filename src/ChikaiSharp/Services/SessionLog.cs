using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ChikaiSharp.Services;

internal sealed class SessionLog : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void LogCallback(int level, nint message, nint user);
    internal LogCallback Callback { get; }
    internal static string Folder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ChikaiSharp",
            "logs"
        );
    private readonly bool sanitize;
    private StreamWriter? writer;
    private readonly object gate = new();

    internal SessionLog(string directory, bool sanitize)
    {
        this.sanitize = sanitize;
        Callback = Write;
        try
        {
            Directory.CreateDirectory(directory);
            string name =
                $"ChikaiSharp_session_{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}_{Guid.NewGuid():N}.log";
            writer = new StreamWriter(
                new FileStream(
                    Path.Combine(directory, name),
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read
                )
            )
            {
                AutoFlush = true,
            };
            var previous = Directory
                .EnumerateFiles(directory, "ChikaiSharp_session_*.log")
                .Where(f =>
                    f != Path.Combine(directory, name) && Filename.IsMatch(Path.GetFileName(f))
                )
                .OrderDescending(StringComparer.Ordinal)
                .Skip(5)
                .ToArray();
            foreach (var file in previous)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                { /* Another session can still be writing. */
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(e.Message);
        }
    }

    private static readonly Regex Filename = new(
        @"^ChikaiSharp_session_\d{8}_\d{6}_\d{7}_[a-f0-9]{32}\.log$",
        RegexOptions.CultureInvariant
    );
    private static readonly Regex Dump = new(
        @"^(?:offset 0  | *[a-f\d]+ [a-f\d]{2} )",
        RegexOptions.IgnoreCase
    );
    private static readonly Regex PrivateValue = new(
        @"\b(?:(?:console|host|server|session|account|psn|public|remote)[ _-]+(?:id|ip|address)|account|duid|(?:access[ _-]|refresh[ _-]|auth[ _-])?token|authorization|(?:login[ _-])?pin|regist[ _-]?key|nonce)\s*[:=]\s*[^\r\n]*|\bsession\s+id\s+[""']?[\w+/=-]{8,}[""']?|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?<!\w)\[?(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?:%\w+)?\]?|\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b|\b[0-9a-f]{16,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    internal static string Redact(string message) =>
        message.Contains('\n') || Dump.IsMatch(message)
            ? "<redacted payload>"
            : PrivateValue.Replace(message, "<redacted>");

    private void Write(int level, nint message, nint user)
    {
        lock (gate)
        {
            if (writer == null)
                return;
            string text = Marshal.PtrToStringUTF8(message) ?? "";
            char severity = level switch
            {
                1 => 'E',
                2 => 'W',
                4 => 'I',
                8 => 'V',
                _ => 'D',
            };
            try
            {
                writer.WriteLine(
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{severity}] {(sanitize ? Redact(text) : text)}"
                );
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            try
            {
                writer?.Dispose();
            }
            catch (IOException e)
            {
                Trace.WriteLine(e.Message);
            }
            writer = null;
        }
    }
}
