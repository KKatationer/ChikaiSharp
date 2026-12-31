using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class StreamLifecycleTests
{
    [TestMethod]
    public async Task ReconnectWaitsForSameHostAcrossWindows()
    {
        string mac = Guid.NewGuid().ToString("N");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var previous = new StreamLifecycle(""))
            previous.TrackRelease(release.Task, mac);
        using var other = new StreamLifecycle(mac + "other");
        await other.WaitForReleaseAsync(() => Assert.Fail("Different host"), CancellationToken.None);
        using var next = new StreamLifecycle(mac.ToUpperInvariant());
        bool waiting = false;
        var pending = next.WaitForReleaseAsync(() => waiting = true, CancellationToken.None);
        Assert.IsTrue(waiting);
        Assert.IsFalse(pending.IsCompleted);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task CancelAttemptLeavesWindowLifetimeActive()
    {
        using var lifecycle = new StreamLifecycle(Guid.NewGuid().ToString());
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken attempt = default;
        var first = lifecycle.StartAsync(token =>
        {
            attempt = token;
            return pending.Task;
        });
        lifecycle.CancelAttempt();
        Assert.IsTrue(attempt.IsCancellationRequested);
        Assert.IsFalse(lifecycle.Token.IsCancellationRequested);
        pending.SetResult();
        await first;
    }

    [TestMethod]
    public async Task ClosingCancelsPendingConnection()
    {
        var lifecycle = new StreamLifecycle(Guid.NewGuid().ToString());
        var initial = lifecycle.StartAsync(token => Task.Delay(Timeout.Infinite, token));
        lifecycle.Dispose();
        await Assert.ThrowsAsync<OperationCanceledException>(() => initial.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}