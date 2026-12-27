namespace Flick;

/// <summary>
/// One audio track as 48 kHz stereo PCM laid out on the shared clock. Time
/// nobody wrote to is silence and costs no memory, which covers loopback
/// devices that deliver nothing while quiet.
/// </summary>
internal sealed class PcmTimeline
{
    public const int Rate = 48_000;
    public const int Channels = 2;

    private readonly Dictionary<long, short[]> _seconds = new();

    public PcmTimeline(string title) => Title = title;

    public string Title { get; }

    public static long FrameAt(long time) => (long)((Int128)time * Rate / Clock.PerSecond);

    public long Bytes { get { lock (_seconds) return _seconds.Count * (long)Rate * Channels * 2; } }

    /// <summary>Mixes interleaved stereo samples in at an absolute frame position.</summary>
    public void Write(long frame, ReadOnlySpan<short> samples)
    {
        // +/-1 is the dither Windows' format converter adds to silence.
        if (samples.IndexOfAnyExceptInRange((short)-1, (short)1) < 0) return;
        lock (_seconds)
        {
            while (samples.Length > 0)
            {
                var (second, at) = Math.DivRem(frame, Rate);
                var count = (int)Math.Min(samples.Length, (Rate - at) * Channels);
                if (!_seconds.TryGetValue(second, out var chunk))
                    _seconds[second] = chunk = new short[Rate * Channels];
                var into = chunk.AsSpan((int)at * Channels, count);
                for (var i = 0; i < count; i++)
                    into[i] = (short)Math.Clamp(into[i] + samples[i], short.MinValue, short.MaxValue);
                samples = samples[count..];
                frame += count / Channels;
            }
        }
    }

    public short[] Read(long frame, int frames)
    {
        var result = new short[frames * Channels];
        lock (_seconds)
        {
            var done = 0;
            while (done < frames)
            {
                var (second, at) = Math.DivRem(frame + done, Rate);
                var count = (int)Math.Min(frames - done, Rate - at);
                if (_seconds.TryGetValue(second, out var chunk))
                    Array.Copy(chunk, at * Channels, result, done * Channels, count * Channels);
                done += count;
            }
        }
        return result;
    }

    /// <summary>Drops audio older than <paramref name="frame"/> unless it belongs to the kept stretch.</summary>
    public void TrimBefore(long frame, long keepFrom = 0, long keepTo = 0)
    {
        lock (_seconds)
        {
            foreach (var second in _seconds.Keys.Where(s => (s + 1) * Rate <= frame && ((s + 1) * Rate <= keepFrom || s * Rate >= keepTo)).ToArray())
                _seconds.Remove(second);
        }
    }
}

/// <summary>Places a capture stream's packets on a timeline without clicks from timestamp jitter.</summary>
internal sealed class PacketPlacer
{
    private const long Tolerance = PcmTimeline.Rate / 50; // 20 ms
    private long _next = long.MinValue;

    public long Place(long time, int frames)
    {
        var at = PcmTimeline.FrameAt(time);
        if (_next != long.MinValue && Math.Abs(at - _next) <= Tolerance) at = _next;
        _next = at + frames;
        return at;
    }
}
