namespace Flick;

/// <summary>Reports a window's new size once it holds still, so dragging an edge restarts once.</summary>
internal sealed class SizeWatch
{
    private (int Width, int Height) _size, _pending;

    public void Reset((int Width, int Height) size) => _size = _pending = size;

    /// <summary>True when two looks in a row see the same size, different from the start.</summary>
    public bool Changed((int Width, int Height) size)
    {
        if (size == (0, 0) || size == _size)
        {
            _pending = _size;
            return false;
        }
        var settled = size == _pending;
        _pending = size;
        return settled;
    }
}
