using ChikaiSharp.Models;
using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class DiscoverySessionTests
{
    [TestMethod]
    public void DisabledLanScanOnlyStartsForAssociatedManualAddresses()
    {
        var manual = new ConsoleEntry("PS5", "127.0.0.1", "", "未知", true, false, 1);
        var registered = manual with { Registered = true, Mac = "ABCDEF123456" };
        using var idle = new DiscoverySession(action => action(), _ => { });
        Assert.IsFalse(idle.Start([manual, registered with { ManualIndex = 0 }], scanLan: false));
        using var directed = new DiscoverySession(action => action(), _ => { });
        Assert.IsTrue(directed.Start([registered], scanLan: false));
    }

    [TestMethod]
    public void ManualAddressWinsUntilTheDirectedResultExpires()
    {
        var found = new FoundHost("192.0.2.1", "PS5", "ABCDEF123456", true, HostPower.Ready, "");
        var manual = new ConsoleEntry("PS5", "console.local", "abcdef123456", "", true, true, 1);
        List<FoundHost> snapshot = [];
        using var session = new DiscoverySession(action => action(), hosts => snapshot = hosts);

        session.Publish(3, [found with { Address = "2001:db8::1" }]);
        session.Publish(-1, [found], manual);
        session.Publish(0, [found]);
        Assert.AreEqual(manual.Address, snapshot.Single().Address);

        session.Publish(-1, [found with { Ps5 = false }, found with { Mac = "000000000000" }], manual);
        Assert.AreEqual(found, snapshot.Single());
        session.Publish(0, []);
        Assert.AreEqual("2001:db8::1", snapshot.Single().Address);
        session.Publish(3, []);
        Assert.AreEqual(0, snapshot.Count);
    }

    [TestMethod]
    public void QueuedSnapshotCannotReplaceResultsAfterRestart()
    {
        var queue = new Queue<Action>();
        var found = new FoundHost("192.0.2.1", "PS5", "ABCDEF123456", true, HostPower.Ready, "");
        List<FoundHost> snapshot = [];
        var previous = new DiscoverySession(queue.Enqueue, hosts => snapshot = hosts);
        previous.Publish(0, [found with { Power = HostPower.Standby }]);
        previous.Dispose();
        previous.Dispose();

        using var current = new DiscoverySession(action => action(), hosts => snapshot = hosts);
        current.Publish(0, [found]);
        queue.Dequeue().Invoke();
        Assert.AreEqual(found, snapshot.Single());
        Assert.ThrowsExactly<ObjectDisposedException>(() => previous.Start([]));
    }
}