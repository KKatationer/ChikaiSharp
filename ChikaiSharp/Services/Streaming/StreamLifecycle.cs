using System.Collections.Concurrent;
using System.Diagnostics;

namespace ChikaiSharp.Services;

internal sealed class StreamLifecycle(string mac) : IDisposable
{
    private sealed record Release(long Timestamp, Task Stopped);

    // A new window can open before the previous window's native resources are gone.
    private static readonly ConcurrentDictionary<string, Release> releases = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan releaseTimeout = TimeSpan.FromSeconds(20);

    private readonly CancellationTokenSource lifetime = new();

    private CancellationTokenSource? attempt;

    internal CancellationToken Token => lifetime.Token;

    internal Task Stopped { get; private set; } = Task.CompletedTask;

    internal async Task StartAsync(Func<CancellationToken, Task> connect)
    {
        using var current = CancellationTokenSource.CreateLinkedTokenSource(Token);
        attempt = current;
        try
        {
            await connect(current.Token);
        }
        finally
        {
            attempt = null;
        }
    }

    internal void CancelAttempt() => attempt?.Cancel();

    internal void TrackRelease(Task stopping, string? finalMac)
    {
        Stopped = stopping;

        if (string.IsNullOrEmpty(finalMac))
            return;

        foreach (var entry in releases)
            if (entry.Value.Stopped.IsCompleted && Stopwatch.GetElapsedTime(entry.Value.Timestamp) >= releaseTimeout)
                releases.TryRemove(entry);

        releases[finalMac] = new Release(Stopwatch.GetTimestamp(), stopping);
    }

    internal async Task WaitForReleaseAsync(Action waiting, CancellationToken cancel)
    {
        await Stopped.WaitAsync(cancel);
        if (mac.Length == 0 || !releases.TryGetValue(mac, out var recent) || (recent.Stopped.IsCompleted && Stopwatch.GetElapsedTime(recent.Timestamp) >= releaseTimeout))
            return;

        waiting();
        await recent.Stopped.WaitAsync(releaseTimeout, cancel);
        var remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(recent.Timestamp);
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, cancel);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}