using System.Buffers.Binary;

namespace Flick;

/// <summary>One video frame as a self-contained moof+mdat pair.</summary>
internal sealed record Fragment(long Pts, bool Key, byte[] Data);

/// <summary>
/// Splits FFmpeg's fragmented MP4 output into the init segment and frames. The
/// bytes are kept untouched, so init + any run of fragments starting on a
/// keyframe is a valid MP4 again.
/// </summary>
internal static class Fmp4
{
    private const int MaxBox = 64 * 1024 * 1024;

    public static async Task ReadAsync(Stream input, Action<byte[]> onInit, Action<Fragment> onFragment, CancellationToken cancel = default)
    {
        using var init = new MemoryStream();
        byte[]? moof = null;
        var header = new byte[8];
        uint timescale = 0;
        while (await input.ReadAtLeastAsync(header, 8, false, cancel) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size < 8 || size > MaxBox) throw new InvalidDataException($"unexpected MP4 box size {size}");
            // A frame's mdat is read straight in behind its moof.
            var prefix = moof != null && header.AsSpan(4).SequenceEqual("mdat"u8) ? moof.Length : 0;
            var box = new byte[prefix + size];
            moof?.AsSpan(0, prefix).CopyTo(box);
            header.CopyTo(box, prefix);
            if (await input.ReadAtLeastAsync(box.AsMemory(prefix + 8), (int)size - 8, false, cancel) < size - 8) return;
            switch (Type(header, 0))
            {
                case "ftyp":
                    init.SetLength(0);
                    init.Write(box);
                    break;
                case "moov":
                    init.Write(box);
                    timescale = Timescale(box);
                    onInit(init.ToArray());
                    break;
                case "moof":
                    moof = box;
                    break;
                case "mdat" when moof != null && timescale != 0:
                    var (time, key) = ParseMoof(moof);
                    onFragment(new Fragment((long)((Int128)time * Clock.PerSecond / timescale), key, box));
                    moof = null;
                    break;
            }
        }
    }

    private static string Type(byte[] data, int box) => System.Text.Encoding.ASCII.GetString(data, box + 4, 4);

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));

    /// <summary>Offset of the first child box with this type, searching along a path of containers.</summary>
    private static int Find(byte[] data, int box, params string[] path)
    {
        foreach (var name in path)
        {
            var end = box + (int)U32(data, box);
            var child = box + 8;
            while (child + 8 <= end && Type(data, child) != name)
            {
                var size = (int)U32(data, child);
                if (size < 8) return -1;
                child += size;
            }
            if (child + 8 > end) return -1;
            box = child;
        }
        return box;
    }

    private static uint Timescale(byte[] moov)
    {
        var mdhd = Find(moov, 0, "trak", "mdia", "mdhd");
        if (mdhd < 0) throw new InvalidDataException("MP4 header has no video track");
        return U32(moov, mdhd + (moov[mdhd + 8] == 1 ? 28 : 20));
    }

    /// <summary>Decode time and sync-sample flag of a single-sample fragment.</summary>
    private static (ulong Time, bool Key) ParseMoof(byte[] moof)
    {
        var tfdt = Find(moof, 0, "traf", "tfdt");
        var tfhd = Find(moof, 0, "traf", "tfhd");
        var trun = Find(moof, 0, "traf", "trun");
        if (tfdt < 0 || tfhd < 0 || trun < 0) throw new InvalidDataException("incomplete MP4 fragment");
        var time = moof[tfdt + 8] == 1
            ? BinaryPrimitives.ReadUInt64BigEndian(moof.AsSpan(tfdt + 12))
            : U32(moof, tfdt + 12);

        uint sampleFlags = 0;
        var flags = U32(moof, tfhd + 8) & 0xFFFFFF;
        var at = tfhd + 16;
        if ((flags & 0x01) != 0) at += 8;
        if ((flags & 0x02) != 0) at += 4;
        if ((flags & 0x08) != 0) at += 4;
        if ((flags & 0x10) != 0) at += 4;
        if ((flags & 0x20) != 0) sampleFlags = U32(moof, at);

        flags = U32(moof, trun + 8) & 0xFFFFFF;
        at = trun + 16;
        if ((flags & 0x001) != 0) at += 4;
        if ((flags & 0x004) != 0) sampleFlags = U32(moof, at);
        else if ((flags & 0x400) != 0)
        {
            if ((flags & 0x100) != 0) at += 4;
            if ((flags & 0x200) != 0) at += 4;
            sampleFlags = U32(moof, at);
        }
        return (time, (sampleFlags & 0x10000) == 0);
    }
}
