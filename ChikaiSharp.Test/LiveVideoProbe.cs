using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ChikaiSharp.Models;
using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

internal sealed class LiveVideoProbe : HwndHost
{
    internal static bool HasIdr(ReadOnlySpan<byte> sample)
    {
        for (int i = 3; i < sample.Length; i++)
            if (
                (sample[i] & 0x1f) == 5
                && sample[i - 1] == 1
                && sample[i - 2] == 0
                && sample[i - 3] == 0
            )
                return true;
        return false;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string cls, string title, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint window);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        nint child = CreateWindowEx(0, "STATIC", "", 0x58000000, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (child == 0)
            throw new System.ComponentModel.Win32Exception();
        return new HandleRef(this, child);
    }

    protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);

    internal static int Run(string[] args)
    {
        string? fixture = args is ["--fixture", var path] ? path : null;
        bool forceGap = args is ["--live-ps5", "--check-frame-gap"];
        bool backlog = args is ["--live-ps5", "--check-backlog"];
        bool recovery = forceGap || args is ["--live-ps5", "--check-recovery"];
        if (fixture == null && !recovery && !backlog && args is not ["--live-ps5"])
        {
            Console.Error.WriteLine("Expected --fixture <path> or --live-ps5.");
            return 2;
        }
        using var surface = new LiveVideoProbe();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var window = new Window
        {
            Content = surface,
            Width = 960,
            Height = 540,
            Title = "PS5 · Media Foundation / D3D11",
            ShowActivated = false,
        };
        int result = 1;
        bool started = false,
            done = false;
        window.Closing += (_, e) =>
        {
            if (started && !done)
            {
                e.Cancel = true;
                stop.Cancel();
            }
        };
        window.ContentRendered += async (_, _) =>
        {
            if (started)
                return;
            started = true;
            nint handle = surface.Handle;
            try
            {
                result = await Task.Run(() => fixture == null ? Connect(handle, recovery, forceGap, backlog, stop.Token) : PlayFixture(handle, fixture, stop.Token));
            }
            catch (Exception ex)
                when (ex
                        is OperationCanceledException
                            or TimeoutException
                            or InvalidOperationException
                            or DllNotFoundException
                            or EntryPointNotFoundException
                            or SharpGen.Runtime.SharpGenException
                            or COMException
                            or IOException
                            or InvalidDataException
                            or System.Net.Sockets.SocketException
                )
            {
                Console.Error.WriteLine($"Probe failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                done = true;
                window.Close();
            }
        };
        new Application().Run(window);
        return result;
    }

    private static int PlayFixture(nint window, string path, CancellationToken cancel)
    {
        var codec = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".h264" => WindowsCodec.H264,
            ".hevc" => WindowsCodec.Hevc,
            ".main10" => WindowsCodec.HevcMain10,
            ".hdr10" => WindowsCodec.Hdr10,
            _ => throw new InvalidDataException("Unknown fixture codec"),
        };
        byte[] bytes = File.ReadAllBytes(path);
        List<int> offsets = [];
        for (int i = 0; i <= bytes.Length - 5; i++)
            if (
                bytes.AsSpan(i, 4).SequenceEqual("\0\0\0\u0001"u8)
                && bytes[i + 4] == (codec == WindowsCodec.H264 ? 0x09 : 0x46)
            )
                offsets.Add(i);
        if (offsets.Count != 120 || offsets[0] != 0)
            throw new InvalidDataException("Expected 120 Annex B samples with access unit delimiters");
        offsets.Add(bytes.Length);
        var samples = Enumerable
            .Range(0, 120)
            .Select(i => new ReadOnlyMemory<byte>(bytes, offsets[i], offsets[i + 1] - offsets[i]));
        var result = WindowsVideo.Play(window, 1920, 1080, 60, samples, cancel, codec: codec);
        VerifyOutput(result);
        return 0;
    }

    private static void VerifyOutput((uint Submitted, uint Presented, uint BeforeDrain) result)
    {
        Console.WriteLine($"input={result.Submitted} presented={result.Presented} beforeDrain={result.BeforeDrain}");
        if (
            result.Submitted != 120
            || result.Presented != result.Submitted
            || result.BeforeDrain == 0
        )
            throw new InvalidOperationException("Incomplete video output");
    }

    internal static (Profile Profile, ConsoleEntry Host) ReadyConsole(
        CancellationToken cancel,
        bool allowStandby = false)
    {
        var profile = new Profile();
        var targets = profile
            .Consoles([])
            .Where(h => h.Registered && h.Ps5 && h.ManualIndex > 0)
            .ToList();
        if (targets.Count != 1 || !IPAddress.TryParse(targets[0].Address, out var ip))
            throw new InvalidOperationException("Expected one registered PS5 with a saved IP address.");
        var host = targets[0];
        var ready = new TaskCompletionSource<HostPower>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var discovery = new ConsoleDiscovery(host.Address, hosts =>
        {
            foreach (var found in hosts)
            {
                if (
                    !found.Ps5
                    || !found.Mac.Equals(host.Mac, StringComparison.OrdinalIgnoreCase)
                    || !IPAddress.TryParse(found.Address, out var peer)
                    || !peer.Equals(ip)
                )
                    continue;
                if (found.Power == HostPower.Ready || (allowStandby && found.Power == HostPower.Standby))
                    ready.TrySetResult(found.Power);
                else if (found.Power == HostPower.Standby)
                    ready.TrySetException(new InvalidOperationException("Registered PS5 is in standby."));
            }
        }))
        {
            try
            {
                var power = ready.Task.WaitAsync(TimeSpan.FromSeconds(12), cancel).GetAwaiter().GetResult();
                return (profile, host with { Power = power });
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException("No matching PS5 ready response from saved address.", ex);
            }
        }
    }

    private static int Connect(nint window, bool recovery, bool forceGap, bool backlog, CancellationToken cancel)
    {
        var (profile, host) = ReadyConsole(cancel);
        var credentials = profile.SessionKeys(host.Mac);
        using var queue = new BlockingCollection<byte[]>(16);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        int lostFrames = 0,
            rejected = 0,
            consumed = 0;
        int damagedFrame = -1,
            dropped = 0,
            requests = 0,
            idrInput = 0;
        bool wholeFrame = false;
        int largestFrame = 0,
            unitsAtRequest = 0;
        long requestedAt = 0,
            idrAt = 0;
        byte[]? recoverySample = null;
        WindowsVideoSession.Sample receive = (data, _, _, _, _) =>
        {
            if (lifetime.IsCancellationRequested)
                return default;
            if (data.Length is 0 or > 4194304 || queue.Count >= queue.BoundedCapacity)
            {
                Interlocked.Increment(ref rejected);
                lifetime.Cancel();
                return new(false, "视频探针收到无效帧或队列已满。");
            }
            var bytes = data.ToArray();
            if (recovery && requestedAt != 0 && recoverySample == null && HasIdr(bytes))
            {
                idrAt = Stopwatch.GetTimestamp();
                recoverySample = bytes;
            }
            if (queue.TryAdd(bytes))
                return new(true);
            Interlocked.Increment(ref rejected);
            lifetime.Cancel();
            return new(false, "视频探针队列已满。");
        };
        Action<int> status = code =>
        {
            if (lifetime.IsCancellationRequested)
                return;
            if (code is -2 or -3)
            {
                if (code == -2 && recovery && dropped > 0)
                {
                    if (++requests == 1)
                        requestedAt = Stopwatch.GetTimestamp();
                }
                else if (recovery)
                {
                    Console.Error.WriteLine("Unexpected frame loss or failed IDR request");
                    lifetime.Cancel();
                }
                return;
            }
            Console.WriteLine(code switch
            {
                0 => "PS5 connected",
                -1 => "PS5 requires login PIN; stopping",
                _ => $"Session ended: reason={code - 1}",
            });
            if (code != 0)
                lifetime.Cancel();
        };
        IEnumerable<ReadOnlyMemory<byte>> Samples()
        {
            while (consumed < 120)
            {
                // The selected profile's parameter sets precede its first frame.
                byte[] frame = queue.Take(lifetime.Token);
                if (consumed == 0)
                    frame = [.. frame, .. queue.Take(lifetime.Token)];
                consumed++;
                if (ReferenceEquals(frame, recoverySample))
                    idrInput = consumed;
                yield return frame;
            }
        }
        var receiver = new VideoPacketReceiver();
        bool Drop(MediaPacket packet)
        {
            if (requests == 1)
            {
                unitsAtRequest++;
                largestFrame = Math.Max(largestFrame, packet.Total - packet.Fec);
            }
            // Static scenes can contain only single-source frames. Exercise a full gap in that case.
            if (damagedFrame == packet.FrameIndex)
            {
                dropped++;
                return true;
            }
            if (
                !forceGap
                && damagedFrame < 0
                && receiver.Frames is >= 30 and < 85
                && packet.UnitIndex == 0
                && packet.Total - packet.Fec >= 2
            )
                damagedFrame = packet.FrameIndex;
            if (
                damagedFrame < 0
                && receiver.Frames >= (forceGap ? 30 : 85)
                && packet.UnitIndex == 0
            )
            {
                damagedFrame = packet.FrameIndex;
                wholeFrame = true;
                dropped++;
                return true;
            }
            return false;
        }
        cancel.ThrowIfCancellationRequested();
        var local = SessionRequest
            .OpenAsync(host.Address, true, credentials.RegKey, cancel)
            .GetAwaiter()
            .GetResult();
        cancel.ThrowIfCancellationRequested();
        using var control = new ControlChannel(local.Address) { PromptPin = _ => status(-1) };
        void Notify(int kind, string? detail)
        {
            if (kind is 1 or 2 or 3 or 5 or 14)
                status(kind switch
                {
                    1 => 0,
                    2 => -1,
                    14 => 2,
                    _ => 3,
                });
        }
        using var ctrl = new ControlSession(
            control,
            local.Target,
            local.Nonce,
            credentials.RegKey,
            credentials.Key,
            Notify);
        if (backlog)
        {
            int shown = 0;
            long resumed = 0;
            long skippedBefore = 0;
            int requestsBefore = 0;
            int recoveries = 0;
            using var done = new ManualResetEventSlim();
            WindowsVideoSession? video = null;
            video = new WindowsVideoSession(window, 60, false, (_, _) => { }, Presented, reason =>
            {
                Console.Error.WriteLine(reason);
                lifetime.Cancel();
            });
            void Presented()
            {
                ArgumentNullException.ThrowIfNull(video);
                shown++;
                if (shown is 61 or 151)
                {
                    double elapsed = Stopwatch.GetElapsedTime(resumed).TotalMilliseconds;
                    long skipped = video.Skipped - skippedBefore;
                    int sent = Volatile.Read(ref requests) - requestsBefore;
                    Console.WriteLine($"frame={shown} resumeToPresentMs={elapsed:F2} skipped={skipped} idrRequests={sent}");
                    if (skipped >= 24 && sent > 0)
                        recoveries++;
                }
                if (shown is 60 or 150)
                {
                    skippedBefore = video.Skipped;
                    requestsBefore = Volatile.Read(ref requests);
                    lifetime.Token.WaitHandle.WaitOne(shown == 60 ? 500 : 1500);
                    resumed = Stopwatch.GetTimestamp();
                }
                if (shown == 240)
                    done.Set();
            }
            try
            {
                using var live = new MediaSession(control, ctrl, true, 4, 60, 15000, false,
                    (video.Receiver, video.Callback), (_, _, _) => { }, Notify)
                {
                    KeyframeRequested = () => Interlocked.Increment(ref requests),
                };
                using var session = new TransportSession(live.Invoke, control, true, 0.05);
                done.Wait(lifetime.Token);
                Console.WriteLine($"shown={shown} skipped={video.Skipped} pending={video.Pending} idrRequests={requests} lost={live.Lost} heartbeats={session.Heartbeats}");
                return recoveries == 2 && video.Pending < 24 && live.Lost == 0
                    && session.Heartbeats >= 2 && session.Failure == null ? 0 : 1;
            }
            finally
            {
                video.StopAsync().GetAwaiter().GetResult();
            }
        }
        using var stream = new MediaSession(
            control,
            ctrl,
            true,
            4,
            60,
            15000,
            true,
            (receiver, receive),
            (_, _, _) => { },
            Notify)
        {
            VideoFilter = recovery ? packet => !Drop(packet) : null,
            KeyframeRequested = () => status(-2),
        };
        try
        {
            using var lan = new TransportSession(stream.Invoke, control, true, 0.05);
            VerifyOutput(WindowsVideo.Play(window, 1920, 1080, 60, Samples(), lifetime.Token));
            lostFrames = (int)stream.Lost;
            if (recovery)
            {
                double delay =
                    idrAt > requestedAt
                        ? Stopwatch.GetElapsedTime(requestedAt, idrAt).TotalMilliseconds
                        : 0;
                Console.WriteLine($"unitsAfterRequest={unitsAtRequest} largestSourceCount={largestFrame}");
                Console.WriteLine($"wholeFrame={wholeFrame} droppedUnits={dropped} idrRequests={requests} " + $"idrInput={idrInput} requestToIdrMs={delay:F2}");
                if (
                    dropped == 0
                    || requests != 1
                    || idrInput is <= 0 or > 110
                    || delay is <= 0 or >= 1000
                    || lostFrames != 1
                )
                    return 1;
            }
            return
                consumed == 120
                && !lifetime.IsCancellationRequested
                && receiver.Frames >= consumed
                && receiver.Failures == (recovery && !wholeFrame ? 1 : 0)
                && receiver.Invalid == 0
                ? 0
                : 1;
        }
        finally
        {
            lifetime.Cancel();
            Console.WriteLine($"packets={receiver.Packets} frames={receiver.Frames} restored={receiver.Restored} " + $"duplicates={receiver.Duplicates} late={receiver.Late} " + $"invalid={receiver.Invalid} failures={receiver.Failures}");
            Console.WriteLine($"consumed={consumed} lost={lostFrames} rejected={rejected} session closed");
        }
    }
}
