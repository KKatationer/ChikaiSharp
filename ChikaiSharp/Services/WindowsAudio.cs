using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class WindowsAudio : IDisposable
{
    internal const int Rate = 48000;
    internal const int Frame = 480;
    internal const int PacketSize = 40;

    private readonly Lock gate = new();
    private readonly AudioUnits soundUnits;
    private readonly MicrophonePackets? microphonePackets;
    private readonly string? output;
    private readonly bool speech;
    private readonly int noiseDb;
    private readonly int echoDb;

    private AudioPlayback? playback;
    private WasapiPlayer? player;
    private WasapiRecorder? microphone;
    private MMDevice? renderDevice;
    private MMDevice? captureDevice;
    private MicrophoneCapture? capture;
    private bool disposed;
    private int restarts;

    internal readonly int bufferBytes;
    internal readonly Func<byte[], int, int> send;
    internal readonly Action<string> error;
    internal volatile float gain = 1;
    internal volatile SpeechProcessor? processor;
    internal long submitted;
    internal long decoded;
    internal long concealed;
    internal long nonSilent;
    internal long networkLost;
    internal long discarded;
    internal long longestGap;
    internal long lastArrival;

    internal static long Now => (long)(Stopwatch.GetTimestamp() * ((double)Rate / Stopwatch.Frequency));
    internal int Restarts => Volatile.Read(ref restarts);
    internal long SubmittedFrames => Interlocked.Read(ref submitted);
    internal long DecodedFrames => Interlocked.Read(ref decoded);
    internal long ConcealedFrames => Interlocked.Read(ref concealed);
    internal long NetworkLost => Interlocked.Read(ref networkLost);
    internal long Discarded => Interlocked.Read(ref discarded);
    internal double MaxGapMs => Volatile.Read(ref longestGap) * 1000d / Stopwatch.Frequency;
    internal long NonSilentFrames => Interlocked.Read(ref nonSilent);
    internal int BufferedBytes => Volatile.Read(ref playback)?.BufferedBytes ?? 0;
    internal int CapacityBytes => Volatile.Read(ref playback)?.CapacityBytes ?? 0;

    static WindowsAudio()
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
    }

    private void Open(DataFlow flow, string? name, Action<MMDevice> start, Action close)
    {
        using var devices = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(name))
        {
            try
            {
                foreach (var device in devices.EnumerateAudioEndPoints(flow, DeviceState.Active))
                {
                    if (device.FriendlyName == name)
                    {
                        start(device);
                        return;
                    }
                    device.Dispose();
                }
            }
            catch (Exception ex) when (DeviceException(ex))
            {
                close();
                throw new InvalidOperationException($"无法打开指定音频设备：{ex.Message}", ex);
            }
            if (flow == DataFlow.Capture)
                throw new InvalidOperationException("所选麦克风不可用，请重新选择。");
            error("所选播放设备不可用，已选择系统默认设备。");
        }
        start(devices.GetDefaultAudioEndpoint(flow, Role.Multimedia));
    }

    private void RenderStopped(object? sender, StoppedEventArgs args)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (gate)
            {
                if (disposed || player == null || sender != player || playback == null)
                    return;

                var reason = args.Exception == null
                ? "播放意外停止"
                : $"{args.Exception.GetType().Name} 0x{args.Exception.HResult:X8}";

                if (restarts >= 2)
                {
                    error(reason);
                    return;
                }

                Trace.WriteLine($"WASAPI 重新打开播放设备：{reason}");
                restarts++;
                Format(playback.WaveFormat.Channels, playback.WaveFormat.SampleRate);
            }
        });
    }

    private void Stopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception != null)
            error(args.Exception.Message);
    }

    private void ClosePlayback()
    {
        if (player != null)
            player.PlaybackStopped -= RenderStopped;
        player?.Dispose();
        player = null;
        playback?.Dispose();
        playback = null;
        renderDevice?.Dispose();
        renderDevice = null;
    }

    private void CloseCapture()
    {
        microphone?.Dispose();
        microphone = null;
        capture?.Dispose();
        capture = null;
        microphonePackets?.ClearHistory();
        processor = null;
        captureDevice?.Dispose();
        captureDevice = null;
    }

    internal static string[] Devices(bool capture)
    {
        List<string> names = new();
        using var devices = new MMDeviceEnumerator();
        var flow = capture ? DataFlow.Capture : DataFlow.Render;
        foreach (var device in devices.EnumerateAudioEndPoints(flow, DeviceState.Active))
            using (device)
                names.Add(device.FriendlyName);
        return names.ToArray();
    }

    internal static IOpusEncoder Encoder()
    {
        var encoder = OpusCodecFactory.CreateEncoder(Rate, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
        encoder.Bitrate = 32000;
        encoder.UseVBR = false;
        encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
        return encoder;
    }

    internal static WasapiPlayer CreatePlayer(MMDevice device) =>
        new WasapiPlayerBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithEventSync()
            .WithLatency(20)
            .Build();

    internal static bool DeviceException(Exception ex) => ex is COMException
        or InvalidOperationException
        or ArgumentException
        or IOException
        or NotSupportedException
        or UnauthorizedAccessException
        or CoreAudioException
        or OpusException;

    internal void Format(int channels, int rate)
    {
        lock (gate)
        {
            if (disposed)
                return;

            ClosePlayback();

            try
            {
                if (channels is not (1 or 2) || rate is not (8000 or 12000 or 16000 or 24000 or Rate))
                    throw new ArgumentException($"Unsupported Opus format: {channels}ch {rate}Hz");

                Open(DataFlow.Render, output, device =>
                {
                    renderDevice = device;
                    playback = new AudioPlayback(this, channels, rate);
                    player = CreatePlayer(device);
                    player.PlaybackStopped += RenderStopped;
                    player.Init(playback);
                    player.Play();
                }, ClosePlayback);
            }
            catch (Exception ex) when (DeviceException(ex))
            {
                ClosePlayback();
                error(ex.Message);
            }
        }
    }

    internal WindowsAudio(
        string outputDevice,
        int bufferBytes,
        bool speech,
        int noiseDb,
        int echoDb,
        Func<byte[], int, int> send,
        Action<string> error)
    {
        output = outputDevice;
        this.bufferBytes = bufferBytes is >= 1920 and <= 19200 ? bufferBytes : 9600;
        this.speech = speech;
        this.noiseDb = noiseDb;
        this.echoDb = echoDb;
        this.send = send;
        this.error = error;
        soundUnits = new AudioUnits(false, Packet);
    }

    internal WindowsAudio(
        string outputDevice,
        int bufferBytes,
        bool speech,
        int noiseDb,
        int echoDb,
        bool ps5,
        Func<byte[], int, int> transmit,
        Action<string> error)
        : this(outputDevice, bufferBytes, speech, noiseDb, echoDb, transmit, error)
    {
        microphonePackets = new MicrophonePackets(ps5, transmit);
        send = microphonePackets.Push;
    }

    internal void Volume(float gain)
    {
        this.gain = float.IsFinite(gain) ? Math.Clamp(gain, 0, 1) : 0;
    }

    internal void BeginStream(int channels, int rate)
    {
        soundUnits.Reset();
        Format(channels, rate);
    }

    internal void Receive(ReadOnlySpan<byte> bytes, int layout)
    {
        soundUnits.Receive(bytes, layout);
    }

    internal void Packet(ReadOnlySpan<byte> compressed)
    {
        lock (gate)
        {
            try
            {
                playback?.Push(compressed);
            }
            catch (Exception ex) when (DeviceException(ex))
            {
                error(ex.Message);
            }
        }
    }

    internal bool Microphone(bool enabled, string? device)
    {
        lock (gate)
        {
            if (disposed)
                return false;

            CloseCapture();

            if (!enabled)
                return true;

            try
            {
                Open(DataFlow.Capture, device, endpoint =>
                {
                    captureDevice = endpoint;
                    microphone = new WasapiRecorderBuilder()
                        .WithDevice(endpoint)
                        .WithSharedMode()
                        .WithEventSync()
                        .WithBufferLength(bufferBytes / 192)
                        .WithFormat(new WaveFormat(Rate, 16, 2))
                        .Build();
                    processor = speech ? new SpeechProcessor(noiseDb, echoDb) : null;
                    capture = new MicrophoneCapture(this, processor);
                    microphone.DataAvailable += capture.Receive;
                    microphone.RecordingStopped += Stopped;
                    microphone.StartRecording();
                }, CloseCapture);
                return true;
            }
            catch (Exception ex) when (DeviceException(ex))
            {
                CloseCapture();
                error(ex.Message);
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            try
            {
                CloseCapture();
            }
            finally
            {
                ClosePlayback();
            }
        }
    }
}