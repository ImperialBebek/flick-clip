using System.Diagnostics;
using Xunit;

namespace Flick.Tests;

/// <summary>
/// Game-window mode without any window: detection is injected and the media is a
/// test pattern. Nothing here captures the screen or a real window.
/// </summary>
public class GameWindowTests
{
    private static readonly RecorderSettings Window = new() { GameWindow = true, SystemAudio = false, Microphone = false };

    static GameWindowTests()
    {
        var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlickDev", "media", "bin");
        Environment.SetEnvironmentVariable("PATH", Environment.GetEnvironmentVariable("PATH") + Path.PathSeparator + media);
    }

    [Fact]
    public void MonitorCaptureStaysTheDefault()
    {
        Assert.False(new RecorderSettings().GameWindow);
        var args = string.Join(' ', VideoCapture.Arguments(new RecorderSettings(), new Encoder("av1_amf"), 0, 1234));
        Assert.Contains("ddagrab", args);
        Assert.DoesNotContain("gfxcapture", args);
        Assert.Contains("-fps_mode cfr -r 60", args);
    }

    [Fact]
    public void EveryEncoderCapturesOnlyTheWindow()
    {
        foreach (var encoder in VideoCapture.Candidates(Window))
        {
            var args = string.Join(' ', VideoCapture.Arguments(Window, encoder, 0, 1234));
            Assert.Contains("gfxcapture=hwnd=1234:max_framerate=60:", args);
            Assert.DoesNotContain("ddagrab", args);
            Assert.DoesNotContain("monitor", args);
            Assert.Contains("-fps_mode vfr", args);
            Assert.DoesNotContain(" -r ", args);
            Assert.Throws<InvalidOperationException>(() => VideoCapture.Arguments(Window, encoder, 0));
        }
    }

    [Fact]
    public void FilterOptionsExistInThisFFmpeg()
    {
        using var process = FFmpeg.Start(["-hide_banner", "-h", "filter=gfxcapture"]);
        var help = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var args = VideoCapture.Arguments(Window, new Encoder("av1_amf"), 0, 1234);
        var source = args[args.IndexOf("-i") + 1];
        foreach (var option in source["gfxcapture=".Length..].Split(':'))
            Assert.Matches($@"(?m)^\s+{option.Split('=')[0]}\s", help);
    }

    [Fact]
    public async Task IdlesWithoutAGameAndNeverFallsBackToTheScreen()
    {
        await using var recorder = new ReplayRecorder(() => null);
        await recorder.StartAsync(Window);
        await Task.Delay(1500);
        Assert.True(recorder.IsRunning);
        Assert.Equal("Waiting for a game", recorder.Status);
        Assert.Equal(0, recorder.BufferedSeconds);
        Assert.Null(recorder.ActiveCodec);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.SaveAsync());
        Assert.Equal("no game is running", error.Message);
    }

    [Fact]
    public async Task AWindowThatIsGoneFailsInsteadOfRecordingSomethingElse()
    {
        // 1 is never a window handle.
        await using var recorder = new ReplayRecorder(() => new Game((uint)Environment.ProcessId, 1, "Gone"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync(Window));
        Assert.Equal("the game window is gone", error.Message);
        Assert.False(recorder.IsRunning);
    }

    [Fact]
    public async Task DetectingAGameEndsTheIdle()
    {
        Game? game = null;
        await using var recorder = new ReplayRecorder(() => game);
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        recorder.StatusChanged += () => changes.Enqueue(recorder.Status);
        await recorder.StartAsync(Window);
        Assert.Equal("Waiting for a game", recorder.Status);
        game = new Game((uint)Environment.ProcessId, 1, "Gone");
        // The next tick tries to start on the (invalid) window and says why it can't.
        for (var i = 0; i < 50 && !recorder.Status.StartsWith("Error:"); i++) await Task.Delay(100);
        Assert.Equal("Error: the game window is gone", recorder.Status);
        game = null;
        for (var i = 0; i < 50 && recorder.Status != "Waiting for a game"; i++) await Task.Delay(100);
        Assert.Equal("Waiting for a game", recorder.Status);
        // The app has no timer of its own: every change must be announced, once.
        Assert.Equal(["Starting", "Waiting for a game", "Error: the game window is gone", "Waiting for a game"], changes);
    }

    [Fact]
    public void ResizesRestartOnlyOnceTheSizeHoldsStill()
    {
        var watch = new SizeWatch();
        watch.Reset((1280, 720));
        Assert.False(watch.Changed((1280, 720)));
        Assert.False(watch.Changed((1500, 800))); // dragging
        Assert.False(watch.Changed((1600, 900)));
        Assert.True(watch.Changed((1600, 900)));
        Assert.False(watch.Changed((0, 0)));      // minimized
    }

    [Fact]
    public void AudioUnderAStalledBufferSurvivesTrimming()
    {
        var track = new PcmTimeline("t");
        for (var second = 0; second < 10; second++) track.Write(second * 48_000L, new short[] { 100, 100 });
        track.TrimBefore(8 * 48_000, 2 * 48_000, 4 * 48_000);
        Assert.Equal(4 * 192_000, track.Bytes); // seconds 2, 3, 8 and 9
    }

    /// <summary>The window path's encoder settings, fed a test pattern that stops drawing for two seconds.</summary>
    [Theory]
    [InlineData("av1_amf")]
    [InlineData("h264_amf")]
    public async Task APauseInDrawingKeepsRealTime(string name)
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "amfrt64.dll"))) return;
        var args = VideoCapture.Arguments(Window, new Encoder(name), 0, 1234);
        args[args.IndexOf("-i") + 1] = "testsrc2=size=1282x722:rate=60:duration=5";
        var filter = args.IndexOf("-vf") + 1;
        args[filter] = "select='not(between(n,60,179))',format=bgra,hwupload," + args[filter];
        args.InsertRange(0, ["-init_hw_device", "d3d11va=d", "-filter_hw_device", "d"]);
        using var process = FFmpeg.Start(args);
        var errors = FFmpeg.TailAsync(process.StandardError);
        var ring = new VideoRing(60, 60);
        var frames = new List<Fragment>();
        await Fmp4.ReadAsync(process.StandardOutput.BaseStream, ring.SetInit, f => { frames.Add(f); ring.Add(f, Clock.Now()); });
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
        Assert.Equal(180, frames.Count); // no duplicates filling the pause
        Assert.InRange((frames[60].Pts - frames[59].Pts) / (double)Clock.PerSecond, 1.95, 2.1);
        Assert.True(frames.Count(f => f.Key) >= 3);

        var folder = Directory.CreateTempSubdirectory("flick-window-").FullName;
        try
        {
            var path = await ClipWriter.WriteAsync(ring.Snapshot()!, [], folder, "window");
            using var decode = FFmpeg.Start(["-v", "info", "-i", path, "-f", "null", "-"]);
            var log = await decode.StandardError.ReadToEndAsync();
            await decode.WaitForExitAsync();
            Assert.Equal(0, decode.ExitCode);
            Assert.Matches(@"Duration: 00:00:0(4\.9|5\.0)", log);
        }
        finally { Directory.Delete(folder, true); }
    }
}
