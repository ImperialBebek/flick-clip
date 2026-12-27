using System.Diagnostics;

namespace Flick;

/// <summary>The one time base shared by video and audio: QPC in 100 ns units, as WASAPI reports it.</summary>
internal static class Clock
{
    public const long PerSecond = 10_000_000;

    public static long Now() => (long)((Int128)Stopwatch.GetTimestamp() * PerSecond / Stopwatch.Frequency);
}
