using System.Diagnostics;
using Xunit;

namespace Flick.Tests;

public sealed class LoopbackTests
{
    // Explicit local test. Only the child player's loopback is recorded.
    private sealed class LoopbackFactAttribute : FactAttribute
    {
        public LoopbackFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FLICK_TEST_LOOPBACK") != "1")
                Skip = "Set FLICK_TEST_LOOPBACK=1 to play a quiet test tone with ffplay.";
        }
    }

    [LoopbackFact]
    public async Task RoutesAudibleChildThroughGameTrack()
    {
        using var tone = Process.Start(new ProcessStartInfo("ffplay.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            Arguments = "-nodisp -autoexit -loglevel error -volume 5 -f lavfi -i sine=frequency=997:duration=4"
        })!;
        try
        {
            var id = (uint)tone.Id;
            using var mixer = new AudioMixer(new RecorderSettings
            {
                PerAppAudio = true, TrackGame = true, TrackVoice = false, TrackOther = false, Microphone = false
            });
            var track = Assert.Single(mixer.Tracks);
            Assert.Equal("Game", track.Title);
            var start = PcmTimeline.FrameAt(Clock.Now());
            for (var i = 0; i < 12 && !tone.HasExited && track.Bytes == 0; i++)
            {
                mixer.Update(pid => pid == id);
                await Task.Delay(200);
            }
            Assert.True(track.Bytes > 0, mixer.Warning ?? "No samples from child");
            await Task.Delay(600);
            var samples = track.Read(start, 4 * PcmTimeline.Rate);
            double Magnitude(int hz)
            {
                double x = 0, y = 0;
                for (int i = 0; i < samples.Length / 2; i++)
                {
                    var phase = 2 * Math.PI * hz * i / PcmTimeline.Rate;
                    x += samples[i * 2] * Math.Cos(phase);
                    y += samples[i * 2] * Math.Sin(phase);
                }
                return Math.Sqrt(x*x + y*y);
            }
            Assert.True(Magnitude(997) > 5 * Math.Max(Magnitude(875), Magnitude(1125)));
        }
        finally
        {
            if (!tone.HasExited) tone.Kill();
            await tone.WaitForExitAsync();
        }
    }
}
