using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ChikaiSharp.Models;
using ChikaiSharp.Services;
using ChikaiSharp.Views;

namespace ChikaiSharp.Test;

[TestClass]
[DoNotParallelize]
[TestCategory("Hardware")]
public sealed class LiveTests
{
    [STATestMethod]
    public void SelectedDeviceScenario()
    {
        string? scenario = Environment.GetEnvironmentVariable("CHIKAI_TEST_SCENARIO");
        if (string.IsNullOrEmpty(scenario))
            Assert.Inconclusive("Set CHIKAI_TEST_SCENARIO to opt into a device test.");

        switch (scenario)
        {
            case "wasapi":
                CheckEndpoint();
                return;
            case "h264":
            case "hevc":
            case "main10":
            case "hdr10":
                PlayFixture(scenario);
                return;
            case "video":
                Assert.AreEqual(0, LiveVideoProbe.Run(["--live-ps5"]));
                return;
            case "recovery":
                Assert.AreEqual(0, LiveVideoProbe.Run(["--live-ps5", "--check-recovery"]));
                return;
            case "backlog":
                Assert.AreEqual(0, LiveVideoProbe.Run(["--live-ps5", "--check-backlog"]));
                return;
            case "frame-gap":
                Assert.AreEqual(0, LiveVideoProbe.Run(["--live-ps5", "--check-frame-gap"]));
                return;
            case "lan":
            case "lan-wake":
            case "lan-hevc":
            case "lan-hdr10":
            case "audio":
            case "interrupt":
            case "psn":
            case "psn-standby":
            case "psn-retry":
                RunWindow(scenario);
                return;
            default:
                Assert.Fail("Unknown CHIKAI_TEST_SCENARIO.");
                return;
        }
    }

    private static void CheckEndpoint()
    {
        string? failure = null;
        using var audio = new WindowsAudio("", 9600, false, 6, 30, (_, _) => 0, reason => Interlocked.CompareExchange(ref failure, reason, null));
        audio.Volume(0);
        audio.Format(2, WindowsAudio.Rate);
        var encoder = new MicrophoneEncoder();
        var pcm = new short[WindowsAudio.Frame * 2];
        var packet = new byte[WindowsAudio.PacketSize];
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 300 && Volatile.Read(ref failure) == null; i++)
        {
            Assert.AreEqual(packet.Length, encoder.Encode(pcm, packet));
            audio.Packet(packet);
            int delay = (i + 1) * 10 - (int)clock.ElapsedMilliseconds;
            if (delay > 0)
                Thread.Sleep(delay);
        }
        Assert.IsNull(failure);
        Assert.AreEqual(144000L, audio.DecodedFrames);
        Assert.AreEqual(0L, audio.NonSilentFrames);
        Assert.IsTrue(audio.SubmittedFrames is >= 132000 and <= 156000);
        Assert.IsTrue(audio.BufferedBytes <= audio.CapacityBytes);
    }

    private static void PlayFixture(string codec)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.{codec}");
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
        bool h264 = codec == "h264";
        string[] arguments =
        [
            "-v",
            "error",
            "-nostdin",
            "-f",
            "lavfi",
            "-i",
            "testsrc2=size=1920x1080:rate=60",
            "-frames:v",
            "120",
            "-preset",
            "ultrafast",
            "-tune",
            "zerolatency",
            "-c:v",
            h264 ? "libx264" : "libx265",
            "-pix_fmt",
            codec is "hdr10" or "main10" ? "yuv420p10le" : "yuv420p",
            h264 ? "-x264-params" : "-x265-params",
            "aud=1:keyint=60:bframes=0",
            "-colorspace",
            codec == "hdr10" ? "bt2020nc" : "bt709",
            "-color_primaries",
            codec == "hdr10" ? "bt2020" : "bt709",
            "-color_trc",
            codec == "hdr10" ? "smpte2084" : "bt709",
            "-f",
            h264 ? "h264" : "hevc",
            path,
        ];
        foreach (var arg in arguments)
            start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)
                ?? throw new IOException("Cannot start FFmpeg");
            if (!process.WaitForExit(120000))
            {
                process.Kill();
                process.WaitForExit();
                Assert.Fail("FFmpeg did not complete within two minutes.");
            }
            Assert.AreEqual(0, process.ExitCode);
            Assert.AreEqual(0, LiveVideoProbe.Run(["--fixture", path]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<(Profile, ConsoleEntry)> RemoteTarget(CancellationToken token)
    {
        var profile = new Profile();
        var access = await PsnLogin.AccessToken(profile, token);
        Assert.IsFalse(string.IsNullOrEmpty(access), "PSN sign-in required.");
        List<RemoteConsole> devices;
        try
        {
            devices = await Psn.DevicesAsync(access, false, token);
        }
        catch (PsnAuthorizationExpiredException)
        {
            access = await PsnLogin.ResumeToken(profile, token);
            devices = await Psn.DevicesAsync(access, false, token);
        }
        var entries = profile.Consoles([]);
        var host = entries
            .Where(h => h.Registered && h.Ps5)
            .DistinctBy(h => h.Mac)
            .Select(h => Psn.AutomaticRoute(h, devices, entries))
            .OfType<ConsoleEntry>()
            .Single(h => h.Remote != null);
        return (profile, host with
        {
            Address = "",
            ManualIndex = 0
        });
    }

    private static void RunWindow(string scenario)
    {
        var app = new App
        {
            OpenMainWindowOnStartup = false,
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };
        app.InitializeComponent();
        var task = app.Dispatcher.InvokeAsync(() => ObserveAsync(scenario)).Task.Unwrap();
        _ = task.ContinueWith(_ => app.Dispatcher.InvokeAsync(app.Shutdown), TaskScheduler.Default);
        app.Run();
        task.GetAwaiter().GetResult();
    }

    private static async Task ObserveAsync(string scenario)
    {
        bool psn = scenario is "psn" or "psn-retry" or "psn-standby";
        bool audio = psn || scenario == "audio";
        var codec = scenario switch
        {
            "lan-hdr10" => WindowsCodec.Hdr10,
            "interrupt" or "lan" or "lan-wake" => WindowsCodec.H264,
            _ => WindowsCodec.Hevc,
        };
        var settings = new VideoSettings("1080p", 60, 0, codec switch
        {
            WindowsCodec.Hdr10 => "h265_hdr",
            WindowsCodec.Hevc => "h265",
            _ => "h264",
        });
        for (int cycle = scenario == "psn-retry" ? 0 : 1; cycle <= 2; cycle++)
        {
            if (cycle == 2 || (scenario == "psn-retry" && cycle == 1))
                await Task.Delay(psn || scenario == "interrupt" ? 10000 : 2000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var (profile, host) = psn
                ? await RemoteTarget(timeout.Token)
                : await Task.Run(() => LiveVideoProbe.ReadyConsole(timeout.Token, scenario == "lan-wake" && cycle == 1));
            bool waking = !psn && host.Power == HostPower.Standby;
            bool wakeSent = false;
            var window = new StreamWindow(profile, host, psn ? host.Remote : null, playbackOverride: settings, includeAudio: audio, udpBindings: scenario == "psn-retry" ? 4 : null)
            {
                ShowActivated = false,
                Width = 960,
                Height = 540,
                IsHitTestVisible = false,
            };
            window.PowerChangeSent += () => wakeSent = true;
            int lastStage = 0;
            window.ConnectionStage += stage => lastStage = stage;
            if (cycle == 0)
                window.ConnectionStage += stage =>
                {
                    if (stage == 3)
                        window.Close();
                };
            var times = new List<long>(4096);
            long allocated = 0;
            int gen0 = 0, gen1 = 0, gen2 = 0;
            TimeSpan paused = default;
            window.PresentationCompleted += () =>
            {
                times.Add(Stopwatch.GetTimestamp());
                if (times.Count == 1 && audio)
                {
                    allocated = GC.GetTotalAllocatedBytes(true);
                    gen0 = GC.CollectionCount(0);
                    gen1 = GC.CollectionCount(1);
                    gen2 = GC.CollectionCount(2);
                    paused = GC.GetTotalPauseDuration();
                }
            };
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            int seconds = cycle == 1 && scenario is not ("interrupt" or "psn-standby") ? 60 : 5;
            long start = Stopwatch.GetTimestamp();
            VideoPacketReceiver? lastReceiver = null;
            ulong lastLost = 0;
            try
            {
                window.Show();
                while (
                    !closed
                    && (
                        times.Count < 2 || Stopwatch.GetElapsedTime(times[0]).TotalSeconds < seconds
                    )
                )
                {
                    if (psn && window.Receiver is { } current)
                    {
                        lastReceiver = current;
                        lastLost = window.Lost;
                    }
                    int startupSeconds = psn ? 150 : waking ? 100 : 20;
                    Assert.IsTrue(Stopwatch.GetElapsedTime(start).TotalSeconds < seconds + startupSeconds, "Stream timeout");
                    await Task.Delay(100);
                }
                if (cycle == 0)
                {
                    Assert.IsTrue(window.Canceled && closed && times.Count == 0 && window.Released);
                    continue;
                }
                Assert.IsFalse(closed, $"Stream ended too early: cycle={cycle} stage={lastStage} frames={times.Count} canceled={window.Canceled} reason={window.EndMessage}");
                if (waking)
                {
                    Assert.IsTrue(wakeSent, "Expected a wake request before streaming.");
                    Console.WriteLine("Standby → wake → streaming");
                }
                Assert.AreEqual(psn, window.RemoteReady);
                if (scenario == "psn-standby")
                {
                    Assert.IsNotNull(window.Session);
                    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window.Closed += (_, _) => disconnected.TrySetResult();
                    Assert.AreEqual(0, window.Session.Command(ControlSession.UiCommand.Standby));
                    Console.WriteLine("PSN standby command sent");
                    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    return;
                }
                Assert.AreEqual(codec, window.Codec);
                Assert.AreEqual((1920u, 1080u), window.Resolution);
                Assert.IsTrue(window.Receiver is { Invalid: 0, Failures: 0 } receiver && receiver.Frames >= seconds * 30);
                Assert.IsTrue(window.Session is { Failure: null } session && session.FeedbackPackets >= seconds * 4 && session.Heartbeats >= seconds - 1);
                Assert.IsTrue(window.ControlChannel?.Datagrams is { Received: > 0, Sent: > 0, Acknowledged: > 0 } udp && udp.Stats.Reports >= seconds * 4);
                Assert.IsTrue(times.Count >= seconds * 30);
                using var process = Process.GetCurrentProcess();
                Assert.IsFalse(process.Modules.Cast<ProcessModule>().Any(m => string.Equals(m.ModuleName, "chikai.dll", StringComparison.OrdinalIgnoreCase)));
                var duration = Stopwatch.GetElapsedTime(times[0], times[^1]).TotalSeconds;
                var intervals = times
                    .Zip(times.Skip(1), (x, y) => Stopwatch.GetElapsedTime(x, y).TotalMilliseconds)
                    .Order()
                    .ToArray();
                double firstMs = Stopwatch.GetElapsedTime(start, times[0]).TotalMilliseconds;
                double p99Ms = intervals[(int)Math.Ceiling(intervals.Length * .99) - 1];
                Console.WriteLine($"cycle={cycle} frames={times.Count} lost={window.Lost} seconds={duration:F2} " + $"firstMs={firstMs:F2} p99Ms={p99Ms:F2}");
                if (audio)
                {
                    long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
                    Console.WriteLine($"hostMiB/s={bytes / 1048576d / duration:F2} GC={GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}/{GC.CollectionCount(2) - gen2} pauseMs={(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F2}");
                    var output = window.Audio;
                    Assert.IsNotNull(output);
                    Assert.AreEqual(0, window.DeviceFailures);
                    Assert.AreEqual(0L, output.NonSilentFrames);
                    Assert.IsTrue(output.DecodedFrames > seconds * 45000 && output.CapacityBytes > 0 && output.BufferedBytes <= output.CapacityBytes && output.ConcealedFrames < output.SubmittedFrames / 20 && Math.Abs(output.SubmittedFrames / 48000d - duration) < 1);
                }
                if (scenario == "interrupt" && cycle == 1)
                {
                    window.ControlChannel!.Disconnect();
                    long interrupted = Stopwatch.GetTimestamp();
                    while (!closed && Stopwatch.GetElapsedTime(interrupted).TotalSeconds < 8)
                        await Task.Delay(100);
                    Assert.IsTrue(closed && window.EndMessage != null);
                }
            }
            finally
            {
                if (psn && (window.Receiver ?? lastReceiver) is { } video)
                    Console.WriteLine($"cycle={cycle} presented={times.Count} receivedFrames={video.Frames} packets={video.Packets} lost={(closed ? lastLost : window.Lost)} invalid={video.Invalid} failures={video.Failures} restored={video.Restored} late={video.Late} duplicates={video.Duplicates}");
                if (!closed)
                    window.Close();
                await window.Stopped.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Assert.IsTrue(closed && window.Released);
        }
    }
}
