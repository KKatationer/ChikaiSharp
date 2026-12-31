using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal sealed class StreamingSession : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly TaskCompletionSource<(SessionEvent Kind, string? Detail)> startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<Task> shutdown;

    private bool playSound;

    internal CancellationToken Token { get; }

    internal Task<(SessionEvent Kind, string? Detail)> Startup => startup.Task;

    internal TransportSession? Network { get; private set; }

    internal PsnSession? Remote { get; private set; }

    internal WindowsVideoSession? Video { get; private set; }

    internal WindowsAudio? Audio { get; private set; }

    internal ControllerService? Pad { get; private set; }

    private void Receive(int kind, ReadOnlySpan<byte> bytes, int value)
    {
        switch (kind)
        {
            case 1:
                Pad?.ResetHaptics();
                if (playSound)
                    Audio?.BeginStream(bytes[0], value);
                break;

            case 2:
                if (playSound)
                    Audio?.Receive(bytes, value);
                break;

            case 3:
                Pad?.ReceiveHaptics(bytes, value);
                break;

            default:
                Pad?.Event(kind, bytes);
                break;
        }
    }

    private void ReleaseDevices()
    {
        using var pad = Pad;
        using var audio = Audio;
        Pad = null;
        Audio = null;
    }

    private async Task StopCoreAsync()
    {
        using var source = lifetime;
        try
        {
            source.Cancel();
            startup.TrySetCanceled(Token);
            Audio?.Microphone(false, null);
        }
        finally
        {
            try
            {
                Network?.Dispose();
            }
            finally
            {
                Network = null;
                var video = Video;
                var remote = Remote;
                Video = null;
                Remote = null;
                try
                {
                    ReleaseDevices();
                }
                finally
                {
                    await Task.WhenAll(
                        video?.StopAsync() ?? Task.CompletedTask,
                        remote?.DisposeAsync().AsTask() ?? Task.CompletedTask);
                }
            }
        }
    }

    internal StreamingSession(CancellationToken cancel)
    {
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Token = lifetime.Token;
        shutdown = new Lazy<Task>(StopCoreAsync);
    }

    internal bool TryReportStartup(SessionEvent kind, string? detail)
    {
        if (Token.IsCancellationRequested)
            return false;

        return kind switch
        {
            SessionEvent.Connected or
            SessionEvent.Pin or
            SessionEvent.StartFailed or
            SessionEvent.Ended or
            SessionEvent.Busy or
            SessionEvent.Canceled => startup.TrySetResult((kind, detail)),
            _ => false,
        };
    }

    internal PsnSession CreateRemote(string token, int bindings)
    {
        Token.ThrowIfCancellationRequested();
        if (Remote != null || Network != null)
            throw new InvalidOperationException("远程会话已创建。");

        Remote = new PsnSession(token, bindings);
        return Remote;
    }

    internal void StartVideo(nint window, uint fps, bool sync, Action<uint, uint> resized, Action presented, Action<string> failed)
    {
        Token.ThrowIfCancellationRequested();
        if (Video != null || Network != null)
            throw new InvalidOperationException("视频会话已启动。");

        Video = new WindowsVideoSession(window, fps, sync, resized, presented, failed);
    }

    internal void StartDevices(Profile profile, DualSenseSettings settings, bool ps5, bool passive, bool soundEnabled, string outputDevice, float volume, Action<string> error)
    {
        Token.ThrowIfCancellationRequested();
        if (Audio != null || Pad != null || Network != null)
            throw new InvalidOperationException("串流设备已启动。");

        playSound = soundEnabled;

        if (!passive)
        {
            Pad = new ControllerService(ps5, error);
            Pad.Gains(settings.HapticGain, settings.RumbleGain);
        }

        Audio = new WindowsAudio(
            passive ? "" : outputDevice,
            profile.Number("audio_buffer_size", 9600, 1920, 19200),
            SessionOptions.Flag(profile, "enable_speech_processing", false),
            profile.Number("noise_suppress_level", 6, 0, 60),
            profile.Number("echo_suppress_level", 30, 0, 60),
            ps5,
            (packet, length) => Network?.Microphone(packet, length) ?? -1,
            error);
        Audio.Volume(passive ? 0 : volume);
    }

    internal void StartNetwork(SessionRequest request, byte[] registration, byte[] key, bool ps5, VideoSettings settings, SessionOptions options, Action<int, string?> notify)
    {
        Token.ThrowIfCancellationRequested();
        if (Network != null)
            throw new InvalidOperationException("主机已有连接。");

        Network = TransportSession.Open(
            request,
            registration,
            key,
            ps5,
            settings,
            options,
            Video,
            Receive,
            notify,
            Remote);
    }

    internal int SetMicrophone(bool enable, string device, out bool active)
    {
        active = false;
        if (Token.IsCancellationRequested || Audio == null || Network == null)
            return -1;

        if (!enable)
            Audio.Microphone(false, null);

        var command = enable ? ControlSession.UiCommand.UnmuteMic : ControlSession.UiCommand.MuteMic;
        int result = Network.Command(command);
        if (enable && result == 0)
        {
            active = Audio.Microphone(true, device);
            if (!active)
                result = Network.Command(ControlSession.UiCommand.MuteMic);
        }

        Pad?.Muted(!active);
        return result;
    }

    internal Task StopAsync()
    {
        return shutdown.Value;
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }
}