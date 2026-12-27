namespace Flick;

internal sealed record VideoSnapshot(byte[] Init, Fragment[] Frames, long Epoch, long FrameDuration)
{
    /// <summary>Clock time of the first frame.</summary>
    public long Start => Epoch + Frames[0].Pts;
    public long Duration => Frames[^1].Pts - Frames[0].Pts + FrameDuration;
}

/// <summary>
/// The encoded video kept in RAM. It always starts on a keyframe and holds the
/// shortest keyframe-aligned stretch that covers the window.
/// </summary>
internal sealed class VideoRing
{
    /// <summary>Typical capture-to-pipe delay of a hardware encoder, on top of the best arrival seen.</summary>
    private const long EncoderDelay = 200_000;

    private readonly object _lock = new();
    private readonly LinkedList<Fragment> _frames = new();
    private readonly LinkedList<LinkedListNode<Fragment>> _keys = new();
    private readonly Queue<(long At, long Offset)> _offsets = new();
    private readonly long _frameDuration;
    private long _window, _maxBytes;
    private byte[]? _init;
    private long _bytes;

    public VideoRing(int seconds, int fps, long maxBytes = long.MaxValue)
    {
        _window = seconds * Clock.PerSecond;
        _frameDuration = Clock.PerSecond / fps;
        _maxBytes = maxBytes;
    }

    public long Bytes { get { lock (_lock) return _bytes; } }

    public void Resize(int seconds, long maxBytes)
    {
        lock (_lock)
        {
            _window = seconds * Clock.PerSecond;
            _maxBytes = maxBytes;
            // Add evicts whole GOPs on the next frame. Snapshot already
            // respects the new duration without interrupting the encoder.
        }
    }

    /// <summary>The stretch of the clock the buffered video covers.</summary>
    public (long Start, long End)? Span
    {
        get
        {
            lock (_lock)
            {
                if (_frames.Count == 0) return null;
                var epoch = _offsets.Min(o => o.Offset) - EncoderDelay;
                return (epoch + _frames.First!.Value.Pts, epoch + _frames.Last!.Value.Pts + _frameDuration);
            }
        }
    }

    public double Seconds
    {
        get
        {
            lock (_lock)
            {
                if (_frames.Count == 0) return 0;
                var span = _frames.Last!.Value.Pts - _frames.First!.Value.Pts + _frameDuration;
                return Math.Min(span, _window) / (double)Clock.PerSecond;
            }
        }
    }

    public void SetInit(byte[] init)
    {
        lock (_lock)
        {
            _init = init;
            _frames.Clear();
            _keys.Clear();
            _offsets.Clear();
            _bytes = 0;
        }
    }

    public void Add(Fragment frame, long arrival)
    {
        lock (_lock)
        {
            if (_frames.Count == 0 && !frame.Key) return;
            var node = _frames.AddLast(frame);
            _bytes += frame.Data.Length;
            if (frame.Key) _keys.AddLast(node);

            // The stream's epoch is the smallest (arrival - pts) of the last 10 s.
            _offsets.Enqueue((arrival, arrival - frame.Pts));
            while (arrival - _offsets.Peek().At > 10 * Clock.PerSecond) _offsets.Dequeue();

            // Drop whole GOPs while the next keyframe still covers the window.
            while (_keys.Count > 1)
            {
                var next = _keys.First!.Next!.Value;
                if (frame.Pts - next.Value.Pts + _frameDuration < _window && _bytes <= _maxBytes) break;
                while (_frames.First != next)
                {
                    _bytes -= _frames.First!.Value.Data.Length;
                    _frames.RemoveFirst();
                }
                _keys.RemoveFirst();
            }
        }
    }

    /// <summary>The last <paramref name="seconds"/> (or everything), starting at the keyframe at or before the cut.</summary>
    public VideoSnapshot? Snapshot(int? seconds = null)
    {
        lock (_lock)
        {
            if (_init == null || _frames.Count == 0) return null;
            var length = seconds is { } s ? Math.Min(s * Clock.PerSecond, _window) : _window;
            var cut = _frames.Last!.Value.Pts + _frameDuration - length;
            var start = _keys.First!.Value;
            foreach (var key in _keys)
            {
                if (key.Value.Pts > cut) break;
                start = key;
            }
            var frames = new List<Fragment>();
            for (var node = start; node != null; node = node.Next) frames.Add(node.Value);
            var epoch = _offsets.Min(o => o.Offset) - EncoderDelay;
            return new VideoSnapshot(_init, frames.ToArray(), epoch, _frameDuration);
        }
    }
}
