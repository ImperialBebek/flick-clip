using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flick;

/// <summary>One WASAPI capture stream, written onto a timeline by its own thread.</summary>
internal sealed class AudioCapture : IDisposable
{
    private const uint Loopback = 0x00020000, AutoConvert = 0x80000000, DefaultQuality = 0x08000000;

    private readonly ManualResetEventSlim _stop = new();
    private readonly ManualResetEventSlim _started = new();
    private readonly Thread _thread;
    private Exception? _error;

    private AudioCapture(Func<Wasapi.IAudioClient> open, bool loopback, PcmTimeline timeline)
    {
        _thread = new Thread(() => Run(open, loopback, timeline)) { IsBackground = true, Name = $"audio {timeline.Title}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _started.Wait();
        if (_error != null)
        {
            _thread.Join();
            throw new InvalidOperationException($"{timeline.Title} audio could not start: {_error.Message}", _error);
        }
    }

    /// <summary>False once the device or process went away.</summary>
    public bool Alive => _thread.IsAlive;

    /// <summary>Everything played on an output device.</summary>
    public static AudioCapture System(string deviceId, PcmTimeline timeline) =>
        new(() => Open(deviceId), true, timeline);

    public static AudioCapture Microphone(string deviceId, PcmTimeline timeline) =>
        new(() => Open(deviceId), false, timeline);

    public static AudioCapture Process(uint processId, PcmTimeline timeline) =>
        new(() => Wasapi.ProcessClient(processId), true, timeline);

    private static Wasapi.IAudioClient Open(string deviceId)
    {
        Marshal.ThrowExceptionForHR(Wasapi.Enumerator().GetDevice(deviceId, out var device));
        return Wasapi.Client(device);
    }

    private void Run(Func<Wasapi.IAudioClient> open, bool loopback, PcmTimeline timeline)
    {
        Wasapi.IAudioClient? client = null;
        Wasapi.IAudioCaptureClient capture;
        try
        {
            client = open();
            var flags = AutoConvert | DefaultQuality | (loopback ? Loopback : 0);
            // A 500 ms buffer polled every 20 ms rides out scheduling stalls under load.
            Marshal.ThrowExceptionForHR(client.Initialize(0, flags, 5_000_000, 0, Wasapi.WaveFormat.Pcm, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(client.GetService(typeof(Wasapi.IAudioCaptureClient).GUID, out var service));
            capture = (Wasapi.IAudioCaptureClient)service;
            Marshal.ThrowExceptionForHR(client.Start());
        }
        catch (Exception e)
        {
            _error = e;
            if (client != null) Marshal.ReleaseComObject(client);
            _started.Set();
            return;
        }
        _started.Set();

        var placer = new PacketPlacer();
        var samples = Array.Empty<short>();
        try
        {
            while (!_stop.Wait(20))
            {
                while (true)
                {
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out var next));
                    if (next == 0) break;
                    Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var frames, out var flags, out _, out var time));
                    var count = frames * PcmTimeline.Channels;
                    if (samples.Length < count) samples = new short[count];
                    if ((flags & 2) != 0) samples.AsSpan(0, count).Clear(); // silent
                    else Marshal.Copy(data, samples, 0, count);
                    Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(frames));

                    // Some drivers and process loopback report no usable timestamp.
                    var now = Clock.Now();
                    if (Math.Abs(now - time) > 2 * Clock.PerSecond) time = now - frames * Clock.PerSecond / PcmTimeline.Rate;
                    timeline.Write(placer.Place(time, frames), samples.AsSpan(0, count));
                }
            }
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"{timeline.Title} audio stopped: {e.Message}");
        }
        finally
        {
            client.Stop();
            Marshal.ReleaseComObject(capture);
            Marshal.ReleaseComObject(client);
        }
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
        _started.Dispose();
    }
}
