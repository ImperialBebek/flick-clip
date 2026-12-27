using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Flick.Tests;

/// <summary>
/// Real FFmpeg on synthetic media only: nothing here captures the desktop, the
/// system audio or a microphone.
/// </summary>
public sealed class MediaTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flick-test-").FullName;

    static MediaTests()
    {
        var media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlickDev", "media", "bin");
        Environment.SetEnvironmentVariable("PATH", Environment.GetEnvironmentVariable("PATH") + Path.PathSeparator + media);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private RecorderSettings Settings => new()
    {
        TestSource = true, Seconds = 4, Fps = 30, MaxHeight = 720, BitrateMbps = 4, OutputFolder = _folder,
    };

    private static string Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(FFmpeg.Find(exe)) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && errors.Result.Length == 0, errors.Result);
        return output;
    }

    private sealed record Stream(string Type, string Codec, double Duration, double Start, int Height, string Title);

    private static List<Stream> Probe(string path)
    {
        using var json = JsonDocument.Parse(Run("ffprobe.exe", "-v", "error", "-show_streams", "-of", "json", path));
        return json.RootElement.GetProperty("streams").EnumerateArray().Select(s => new Stream(
            s.GetProperty("codec_type").GetString()!,
            s.GetProperty("codec_name").GetString()!,
            double.Parse(s.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(s.GetProperty("start_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
            s.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
            s.GetProperty("tags").TryGetProperty("handler_name", out var t) ? t.GetString()! : "")).ToList();
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("auto", "h264")]
    public async Task RecordsAndSavesAPlayableClip(string encoder, string codec)
    {
        await using var recorder = new ReplayRecorder();
        await recorder.StartAsync(Settings with { Encoder = encoder, Codec = codec, PerAppAudio = true });
        Assert.True(recorder.IsRunning);
        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.InRange(recorder.BufferedSeconds, 3.5, 4);
        var live = Settings with { Encoder = encoder, Codec = codec, PerAppAudio = true };
        Assert.True(await recorder.TryResizeAsync(live with { Seconds = 6 }));
        Assert.True(recorder.BufferedSeconds >= 3.5);
        Assert.False(await recorder.TryResizeAsync(live with { Fps = 60 }));
        Assert.True(await recorder.TryResizeAsync(live));
        Assert.StartsWith("Recording test source", recorder.Status);
        Assert.Empty(Directory.GetFiles(_folder)); // nothing on disk until a save

        var watch = Stopwatch.StartNew();
        var path = await recorder.SaveAsync();
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
        Assert.Matches(@"clip_\d{4}-\d\d-\d\d_\d{6}\.mp4$", path);
        Assert.Equal([path], Directory.GetFiles(_folder));

        var streams = Probe(path);
        Assert.Equal(["video", "audio", "audio", "audio"], streams.Select(s => s.Type));
        Assert.Equal(["Game", "Voice", "Mic"], streams.Skip(1).Select(s => s.Title));
        var video = streams[0];
        if (codec == "h264") Assert.Equal("h264", video.Codec);
        else Assert.Contains(video.Codec, new[] { "av1", "h264" });
        Assert.Equal(720, video.Height);
        Assert.InRange(video.Duration, 3.8, 5.1);
        Assert.InRange(video.Start, 0, 0.1);
        foreach (var audio in streams.Skip(1))
        {
            Assert.InRange(audio.Duration, video.Duration - 0.15, video.Duration + 0.15);
            Assert.InRange(audio.Start, -0.1, 0.1);
        }
        Run("ffmpeg.exe", "-v", "error", "-i", path, "-f", "null", "-"); // decodes cleanly
        Run("ffmpeg.exe", "-v", "error", "-i", path, "-map", "0:v", "-frames:v", "1", "-f", "null", "-");

        // The tone has to be in the track, not just the silence around it.
        var raw = Path.Combine(_folder, "mic.raw");
        Run("ffmpeg.exe", "-v", "error", "-i", path, "-map", "0:a:2", "-f", "s16le", raw);
        var bytes = File.ReadAllBytes(raw);
        var samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        Assert.True(samples.Skip(samples.Length / 4).Take(samples.Length / 2).Average(s => Math.Abs((int)s)) > 1000);

        var shortPath = await recorder.SaveAsync(1);
        Assert.InRange(Probe(shortPath)[0].Duration, 0.9, 2.2);
    }

    [Fact]
    public async Task StopsCleanlyAndCanRestart()
    {
        await using var recorder = new ReplayRecorder();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.SaveAsync());
        Assert.Empty(OwnEncoders());
        await recorder.StartAsync(Settings);
        await recorder.StartAsync(Settings with { SystemAudio = false, Microphone = false });
        await Task.Delay(1500);
        var streams = Probe(await recorder.SaveAsync());
        Assert.Equal("video", Assert.Single(streams).Type);
        await recorder.StopAsync();
        Assert.False(recorder.IsRunning);
        Assert.Equal(0, recorder.BufferedSeconds);
        Assert.Equal("Stopped", recorder.Status);
        Assert.Empty(OwnEncoders());
    }

    [Fact]
    public async Task RecoversWhenTheEncoderProcessDies()
    {
        await using var recorder = new ReplayRecorder();
        await recorder.StartAsync(Settings);
        foreach (var id in OwnEncoders()) Process.GetProcessById((int)id).Kill();
        await Task.Delay(5000);
        Assert.StartsWith("Recording", recorder.Status);
        Assert.InRange(recorder.BufferedSeconds, 0.5, 4);
    }

    [Fact]
    public async Task FailedStartReportsWhyAndLeavesNothingRunning()
    {
        await using var recorder = new ReplayRecorder();
        // Resolve the selected monitor before any encoder can start.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync(
            Settings with { TestSource = false, MonitorIndex = 99, SystemAudio = false, Microphone = false }));
        Assert.Contains("Selected display is unavailable", error.Message);
        Assert.False(recorder.IsRunning);
        Assert.StartsWith("Error:", recorder.Status);
        Assert.Empty(OwnEncoders());
    }

    /// <summary>FFmpeg children of this test process, never anyone else's.</summary>
    private static List<uint> OwnEncoders() => Processes.Snapshot()
        .Where(p => p.Value.Parent == Environment.ProcessId && p.Value.Name.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        .Select(p => p.Key).Where(Running).ToList();

    // The process snapshot can still list one that has already exited.
    private static bool Running(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }

    /// <summary>The GPU scale-and-encode chain the desktop path uses, fed a test pattern.</summary>
    [Theory]
    [InlineData("av1_amf")]
    [InlineData("h264_amf")]
    public async Task HardwareChainEncodesOneKeyframePerSecond(string name)
    {
        if (!OperatingSystem.IsWindows() || !HasAmf()) return;
        var args = VideoCapture.Arguments(new RecorderSettings(), new Encoder(name), 0);
        var input = args.IndexOf("-i");
        args[input + 1] = "testsrc2=size=2560x1440:rate=60";
        args.InsertRange(input + 2, ["-frames:v", "150"]);
        args[args.IndexOf("-vf") + 1] = "format=bgra,hwupload," + args[args.IndexOf("-vf") + 1];
        args.InsertRange(0, ["-init_hw_device", "d3d11va=d", "-filter_hw_device", "d"]);
        using var process = FFmpeg.Start(args);
        var errors = FFmpeg.TailAsync(process.StandardError);
        var frames = new List<Fragment>();
        byte[]? init = null;
        await Fmp4.ReadAsync(process.StandardOutput.BaseStream, i => init = i, frames.Add);
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
        Assert.Equal(150, frames.Count);
        var keys = frames.Select((f, i) => (f, i)).Where(x => x.f.Key).Select(x => x.i).ToList();
        Assert.InRange(keys.Count, 3, 4);
        Assert.Equal(0, keys[0]);
        Assert.All(keys.Zip(keys.Skip(1), (a, b) => b - a), gap => Assert.InRange(gap, 59, 62));

        // Init plus the frames from a later keyframe is a valid clip on its own.
        var snapshot = new VideoSnapshot(init!, frames.Skip(keys[1]).ToArray(), 0, Clock.PerSecond / 60);
        var path = await ClipWriter.WriteAsync(snapshot, [], _folder, "hw");
        var video = Assert.Single(Probe(path));
        Assert.Equal(1080, video.Height);
        Assert.InRange(video.Start, 0, 0.05);
        Assert.InRange(video.Duration, 1.4, 1.6);
        Run("ffmpeg.exe", "-v", "error", "-i", path, "-f", "null", "-");
    }

    private static bool HasAmf() => File.Exists(Path.Combine(Environment.SystemDirectory, "amfrt64.dll"));

    /// <summary>Per-app capture activation, pointed at this silent test process only.</summary>
    [Fact]
    public async Task ProcessLoopbackInteropActivates()
    {
        var track = new PcmTimeline("self");
        using var capture = AudioCapture.Process((uint)Environment.ProcessId, track);
        await Task.Delay(200);
        Assert.True(capture.Alive);
        Assert.Equal(0, track.Bytes);
    }

    [Fact]
    public void ListsMonitorsAndReadsSystemState()
    {
        Assert.NotEmpty(ReplayRecorder.ListMonitors());
        Assert.All(ReplayRecorder.ListMicrophones(), m => Assert.NotEmpty(m.Id));
        Assert.Contains((uint)Environment.ProcessId, Processes.Snapshot().Keys);
        _ = Wasapi.SessionProcesses();
        _ = new Games().Detect();
    }
}
