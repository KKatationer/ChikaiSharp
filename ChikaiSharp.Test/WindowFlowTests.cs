using ChikaiSharp.ViewModels;
using ChikaiSharp.Views;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class WindowFlowTests
{
    [TestMethod]
    public void FirstFrameUpdatesConnectionWithoutLosingDeviceWarning()
    {
        var model = new StreamWindowViewModel(_ => { });
        model.Connected(0, false);
        model.Warn("音频设备异常");
        Assert.IsTrue(model.Connecting);
        model.FirstFrame();
        Assert.IsFalse(model.Connecting);
        Assert.AreEqual("已连接 · 音频设备异常", model.Status);
        Assert.IsTrue(model.KeepMenuVisible);
        model.Stop("连接结束");
        model.FirstFrame();
        Assert.AreEqual("连接结束", model.Status);
        model.BeginConnection();
        Assert.AreEqual("正在连接…", model.Status);
    }

    [TestMethod]
    [DataRow(0, true, "已连接")]
    [DataRow(1, true, "已连接 · 音频已关闭")]
    [DataRow(2, false, "已连接 · 视频已关闭")]
    [DataRow(3, false, "已连接 · 音频和视频已关闭")]
    public void ConnectedDoesNotWaitForUnneededFrame(int tracks, bool presented, string status)
    {
        var model = new StreamWindowViewModel(_ => { });
        model.Connected(tracks, presented);
        Assert.IsFalse(model.Connecting);
        Assert.AreEqual(status, model.Status);
        Assert.IsFalse(model.KeepMenuVisible);
    }

    [TestMethod]
    public void RegistrationUsesOnlineIdOnlyForLegacyPs4()
    {
        Assert.IsNull(RegistrationDialog.Validate(" console ", 800, " user ", "00123456", "0123", out var legacy));
        Assert.IsNotNull(legacy);
        Assert.AreEqual("user", legacy.OnlineId);
        Assert.AreEqual("console", legacy.Address);
        Assert.AreEqual(123456u, legacy.Code);
        Assert.AreEqual("0123", legacy.LoginPin);
        Assert.IsNotNull(RegistrationDialog.Validate("console", 1000, "user", "00123456", "", out _));
        Assert.IsNull(RegistrationDialog.Validate("console", 1000100, "AQIDBAUGBwg=", "00123456", "", out var ps5));
        Assert.IsNotNull(ps5);
        Assert.IsNull(ps5.OnlineId);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, ps5.Account);
    }

    [TestMethod]
    [DataRow("", "12345678", "")]
    [DataRow("console", "1234567X", "")]
    [DataRow("console", "12345678", "012")]
    public void InvalidRegistrationDoesNotProduceInput(string address, string code, string pin)
    {
        Assert.IsNotNull(RegistrationDialog.Validate(address, 900, "AQIDBAUGBwg=", code, pin, out var input));
        Assert.IsNull(input);
    }
}