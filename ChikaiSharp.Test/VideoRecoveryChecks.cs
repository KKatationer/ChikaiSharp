using ChikaiSharp.Models;
using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class VideoRecoveryChecks
{
    [TestMethod]
    public async Task FullQueueRequestsIdrWithoutEndingSession()
    {
        using var resume = new ManualResetEventSlim();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        await using var video = new WindowsVideoSession(1, 60, false, (_, _) =>
        {
            paused.TrySetResult();
            resume.Wait();
        }, () => Assert.Fail("Unexpected presentation"), failures.Add);
        try
        {
            Assert.IsTrue(video.Callback([7], 1280, 720, 0).Accepted);
            Assert.IsTrue(video.Callback([0, 0, 1, 5], 0, 0, 0).Accepted);
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (ushort i = 1; i < 24; i++)
                Assert.IsTrue(video.Callback([1], 0, 0, 0, i).Accepted);
            Assert.AreEqual(24, video.Pending);
            var overflow = video.Callback([1], 0, 0, 0, 24);
            Assert.IsFalse(overflow.Accepted);
            Assert.IsTrue(overflow.RequestIdr);
            Assert.IsNull(overflow.Failure);
            Assert.AreEqual(0, video.Pending);
            Assert.IsTrue(video.Callback([0, 0, 1, 5], 0, 0, 0, 25).Accepted);
            Assert.IsTrue(video.Callback([1], 0, 0, 0, 26).Accepted);
            Assert.AreEqual(2, video.Pending);
        }
        finally
        {
            var stop = video.StopAsync();
            resume.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(0, failures.Count);
    }

    [TestMethod]
    public void OverflowReusesOnlyFreshContiguousKeyframesAcrossWrap()
    {
        var buffer = new VideoBuffer();
        var header = new VideoBuffer.Header([7], 1280, 720, WindowsCodec.H264);
        buffer.Configure(header);
        buffer.Push([5], 1, true, 1);
        using var samples = buffer.Samples(header, CancellationToken.None).GetEnumerator();
        Assert.IsTrue(samples.MoveNext());
        Assert.IsFalse(buffer.Flush);
        for (int i = 0; i < 24; i++)
            buffer.Push([(byte)i], (ushort)(65512 + i), i == 22, 100);
        Assert.IsTrue(buffer.Push([24], 0, false, 200));
        Assert.AreEqual(3, buffer.Pending);
        Assert.IsTrue(samples.MoveNext());
        Assert.IsTrue(buffer.Flush);
        CollectionAssert.AreEqual(new byte[] { 7, 22 }, samples.Current.ToArray());
        Assert.IsTrue(samples.MoveNext());
        Assert.IsFalse(buffer.Flush);
        Assert.AreEqual((byte)23, samples.Current.Span[0]);
        Assert.AreEqual(22L, buffer.Skipped);
    }

    [TestMethod]
    [DataRow(101, 24)]
    [DataRow(1, 25)]
    public void OldOrBrokenSuffixWaitsForIndependentFrame(int age, int index)
    {
        var buffer = new VideoBuffer();
        for (ushort i = 0; i < 24; i++)
            buffer.Push([1], i, i == 22, 1);
        Assert.IsFalse(buffer.Push([1], (ushort)index, false, 1 + age));
        Assert.IsFalse(buffer.Push([1], 26, false, 200));
        Assert.AreEqual(0, buffer.Pending);
        Assert.IsTrue(buffer.Push([5], 27, true, 201));
        Assert.AreEqual(1, buffer.Pending);
    }

    [TestMethod]
    public void CatchUpKeepsDecodingAndProfileChangeDiscardsOldFrames()
    {
        var buffer = new VideoBuffer();
        var header = new VideoBuffer.Header([7], 1280, 720, WindowsCodec.H264);
        buffer.Configure(header);
        buffer.Push([1], 1, true, 1);
        for (ushort i = 2; i <= 5; i++)
            buffer.Push([(byte)i], i, false, 90);
        buffer.Displayed(90);
        Assert.IsFalse(buffer.SkipDisplay(100));
        Assert.IsTrue(buffer.SkipDisplay(101));
        using var samples = buffer.Samples(header, CancellationToken.None).GetEnumerator();
        Assert.IsTrue(samples.MoveNext());
        Assert.IsTrue(samples.MoveNext());
        Assert.AreEqual((byte)2, samples.Current.Span[0]);
        Assert.IsTrue(buffer.SkipDisplay(102));
        Assert.IsTrue(samples.MoveNext());
        Assert.IsFalse(buffer.SkipDisplay(103));
        var next = new VideoBuffer.Header([8], 1920, 1080, WindowsCodec.Hevc);
        buffer.Configure(next);
        Assert.IsFalse(samples.MoveNext());
        Assert.IsFalse(buffer.Push([1], 6, false, 120));
        Assert.IsTrue(buffer.Push([9], 7, true, 121));
        CollectionAssert.AreEqual(new byte[] { 8, 9 }, buffer.Samples(next, CancellationToken.None).First().ToArray());
    }

    [TestMethod]
    public void RepeatedResetsStillRespectRequestInterval()
    {
        var recovery = new KeyframeRecovery();
        Assert.AreEqual(KeyframeRecovery.Action.Request, recovery.Update(true, false, 100));
        Assert.AreEqual(KeyframeRecovery.Action.Pass, recovery.Update(false, true, 101));
        Assert.AreEqual(KeyframeRecovery.Action.Skip, recovery.Update(true, false, 1099));
        Assert.AreEqual(KeyframeRecovery.Action.Request, recovery.Update(false, false, 1100));
    }
}