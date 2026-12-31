using NAudio.CoreAudioApi;
using System.Runtime.InteropServices;

namespace ChikaiSharp.Services;

internal sealed class MicrophoneCapture : IDisposable
{
    private readonly AudioRingBuffer queue;
    private readonly Thread worker;
    private readonly MicrophoneEncoder encoder = new();

    private bool stopping;
    private long end;

    internal MicrophoneCapture(WindowsAudio owner, SpeechProcessor? filter)
    {
        queue = new AudioRingBuffer(owner.bufferBytes * 4);
        worker = new Thread(() => Run(owner, filter)) { IsBackground = true, Name = "Microphone" };
        worker.Start();
    }

    internal void Receive(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long timestamp)
    {
        lock (queue)
        {
            end = WindowsAudio.Now;
            queue.Write(MemoryMarshal.Cast<byte, short>(data));
            Monitor.Pulse(queue);
        }
    }

    private void Run(WindowsAudio owner, SpeechProcessor? filter)
    {
        var pcm = new short[WindowsAudio.Frame * 2];
        var packet = new byte[WindowsAudio.PacketSize];
        try
        {
            bool failed = false;
            while (true)
            {
                long first;
                lock (queue)
                {
                    while (!stopping && queue.Count < pcm.Length)
                        Monitor.Wait(queue);

                    if (stopping)
                        return;

                    first = end - queue.Count / 2;
                    queue.Read(pcm);
                }

                filter?.Process(pcm, first);

                int n = encoder.Encode(pcm, packet);
                if (n != WindowsAudio.PacketSize)
                    throw new InvalidOperationException($"Opus frame size: {n}");

                int result = owner.send(packet, n);
                if (!failed && result != 0)
                    owner.error($"Microphone send failed: {result}");

                failed = result != 0;
            }
        }
        catch (Exception ex) when (WindowsAudio.DeviceException(ex))
        {
            owner.error(ex.Message);
        }
    }

    public void Dispose()
    {
        lock (queue)
        {
            stopping = true;
            Monitor.Pulse(queue);
        }

        if (Thread.CurrentThread != worker)
            worker.Join();
    }
}