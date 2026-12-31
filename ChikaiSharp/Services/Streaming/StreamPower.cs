using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

// Windows tracks execution state per thread. Both calls run on the window dispatcher.
internal sealed class StreamPower
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;
    private uint previous;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    internal void KeepAwake()
    {
        if (previous != 0)
            return;

        previous = SetThreadExecutionState(Continuous | SystemRequired);
        if (previous == 0)
            Trace.WriteLine("Windows 未接受串流防睡眠请求。");
    }

    internal void Restore()
    {
        if (previous == 0)
            return;
        if (SetThreadExecutionState(previous | Continuous) == 0)
        {
            Trace.WriteLine("无法恢复串流前的 Windows 电源请求。");
            return;
        }
        previous = 0;
    }
}