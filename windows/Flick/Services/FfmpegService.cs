using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flick.App.Helpers;
using Flick.App.Models;

namespace Flick.App.Services;

public sealed class FfmpegService
{
    private const double BudgetMargin = 0.94;
    private static readonly SemaphoreSlim ThumbnailGate = new(2, 2);

    public string ThumbnailsFolder { get; } = Path.Combine(SettingsStore.AppDataFolder, "thumbnails");
    public string FilmstripsFolder { get; } = Path.Combine(SettingsStore.AppDataFolder, "cache", "filmstrips");
    public string TrackCacheFolder { get; } = Path.Combine(SettingsStore.AppDataFolder, "cache", "tracks");
    private const long MaxTrackCacheBytes = 250L * 1024 * 1024;

    public string? FfmpegPath => FindTool("ffmpeg.exe");
    public string? FfprobePath => FindTool("ffprobe.exe");
    public bool IsFfmpegAvailable => FfmpegPath is not null;
    public bool IsFfprobeAvailable => FfprobePath is not null;

    private static string? FindTool(string exeName)
    {
        // 1. Beside app binary (production layout)
        var beside = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(beside))
            return beside;

        // 2. Dev toolchain folder supplied by integration setup
        var devDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlickDev", "media", "bin", exeName);
        if (File.Exists(devDir))
            return devDir;

        // 3. PATH fallback
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    public string GetThumbnailPath(string clipPath)
    {
        var fi = new FileInfo(clipPath);
        var key = $"{clipPath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        return Path.Combine(ThumbnailsFolder, $"{hash}.jpg");
    }

    public async Task<string?> EnsureThumbnailAsync(string clipPath, double? durationSeconds, CancellationToken ct)
    {
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null || !File.Exists(clipPath))
            return null;

        Directory.CreateDirectory(ThumbnailsFolder);
        var thumbPath = GetThumbnailPath(clipPath);
        if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
            return thumbPath;

        await ThumbnailGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
                return thumbPath;

            double seek = durationSeconds.HasValue && durationSeconds.Value > 2.0
                ? Math.Min(durationSeconds.Value * 0.25, 5.0)
                : 0.5;

            var tmpPath = thumbPath + ".part.jpg";
            TryDelete(tmpPath);

            var psi = CreateStartInfo(ffmpeg);
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(seek.ToString("0.###", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(clipPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=480:-2");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add(tmpPath);

            var (code, _) = await RunProcessAsync(psi, ct).ConfigureAwait(false);
            if (code == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
            {
                File.Move(tmpPath, thumbPath, overwrite: true);
                return thumbPath;
            }
            TryDelete(tmpPath);
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ThumbnailGate.Release();
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClipMediaInfo> _probed = new();

    /// <summary>Probe for library cards, remembered until the file changes. The result is shared, so don't edit it.</summary>
    public async Task<ClipMediaInfo?> ProbeCachedAsync(string clipPath, CancellationToken ct)
    {
        var file = new FileInfo(clipPath);
        if (!file.Exists) return null;
        var key = $"{clipPath}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        if (_probed.TryGetValue(key, out var known)) return known;
        var info = await ProbeClipAsync(clipPath, ct).ConfigureAwait(false);
        if (info is not null) _probed[key] = info;
        return info;
    }

    public async Task<ClipMediaInfo?> ProbeClipAsync(string clipPath, CancellationToken ct)
    {
        var ffprobe = FfprobePath;
        if (ffprobe is null || !File.Exists(clipPath))
            return null;

        try
        {
            var psi = CreateStartInfo(ffprobe);
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-print_format");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("-show_format");
            psi.ArgumentList.Add("-show_streams");
            psi.ArgumentList.Add(clipPath);

            var (code, stdout) = await RunProcessCaptureStdoutAsync(psi, ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;

            double duration = 0;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durProp) &&
                double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                duration = d;
            }

            int width = 0, height = 0;
            double fps = 0;
            string videoCodec = "";
            var audioTracks = new List<AudioTrackInfo>();
            int audioIdx = 0;

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var codecType = stream.TryGetProperty("codec_type", out var ctProp) ? ctProp.GetString() : "";
                    var codecName = stream.TryGetProperty("codec_name", out var cnProp) ? cnProp.GetString() ?? "" : "";
                    int streamIndex = stream.TryGetProperty("index", out var idxProp) ? idxProp.GetInt32() : 0;

                    if (codecType == "video" && height == 0)
                    {
                        videoCodec = codecName;
                        if (stream.TryGetProperty("width", out var w)) width = w.GetInt32();
                        if (stream.TryGetProperty("height", out var h)) height = h.GetInt32();
                        if (stream.TryGetProperty("r_frame_rate", out var rfr))
                            fps = ParseFrameRate(rfr.GetString());
                        if (duration <= 0 &&
                            stream.TryGetProperty("duration", out var sdProp) &&
                            double.TryParse(sdProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd))
                        {
                            duration = sd;
                        }
                    }
                    else if (codecType == "audio")
                    {
                        string title = "";
                        if (stream.TryGetProperty("tags", out var tags))
                        {
                            if (tags.TryGetProperty("title", out var t))
                                title = t.GetString() ?? "";
                            else if (tags.TryGetProperty("handler_name", out var hn))
                                title = hn.GetString() ?? "";
                        }
                        if (string.IsNullOrWhiteSpace(title) || title.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase))
                        {
                            title = audioIdx switch
                            {
                                0 => "Game audio",
                                1 => "Microphone",
                                _ => $"Audio track {audioIdx + 1}"
                            };
                        }

                        int channels = stream.TryGetProperty("channels", out var ch) ? ch.GetInt32() : 0;
                        int sampleRate = 0;
                        if (stream.TryGetProperty("sample_rate", out var sr))
                            int.TryParse(sr.GetString(), out sampleRate);

                        audioTracks.Add(new AudioTrackInfo
                        {
                            StreamIndex = streamIndex,
                            AudioIndex = audioIdx,
                            Title = title,
                            Codec = codecName,
                            Channels = channels,
                            SampleRate = sampleRate
                        });
                        audioIdx++;
                    }
                }
            }

            return new ClipMediaInfo
            {
                DurationSeconds = duration,
                Width = width,
                Height = height,
                VideoCodec = videoCodec,
                Fps = fps,
                AudioTracks = audioTracks
            };
        }
        catch
        {
            return null;
        }
    }

    public static double SnapStartToKeyframe(IReadOnlyList<double> keyframes, double targetSeconds)
    {
        if (keyframes.Count == 0)
            return 0.0;
        for (int i = keyframes.Count - 1; i >= 0; i--)
        {
            if (keyframes[i] <= targetSeconds + 1e-3)
                return keyframes[i];
        }
        return keyframes[0];
    }

    public async Task<List<double>> GetKeyframesAsync(string clipPath, CancellationToken ct)
    {
        if (!File.Exists(clipPath)) return [];
        try
        {
            var times = await ReadKeyframesFastAsync(clipPath, ct).ConfigureAwait(false)
                ?? await ScanKeyframesAsync(clipPath, ct).ConfigureAwait(false);
            times.Sort();
            var deduped = new List<double>(times.Count);
            foreach (var t in times)
            {
                if (deduped.Count == 0 || Math.Abs(t - deduped[^1]) > 1e-4)
                    deduped.Add(t);
            }
            return deduped;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Discards other frames in the demuxer, which skips their data instead of reading the whole clip.
    /// Null when the clip has reordered frames (B-frames): FFmpeg reports wrong presentation times for those in this mode.
    /// </summary>
    private async Task<List<double>?> ReadKeyframesFastAsync(string clipPath, CancellationToken ct)
    {
        if (FfmpegPath is not { } ffmpeg) return null;
        var psi = CreateStartInfo(ffmpeg);
        foreach (var arg in new[] { "-v", "error", "-copyts", "-discard:v", "nokey", "-i", clipPath, "-map", "0:v:0", "-c", "copy", "-f", "framecrc", "-" })
            psi.ArgumentList.Add(arg);
        var (code, stdout) = await RunProcessCaptureStdoutAsync(psi, ct).ConfigureAwait(false);
        if (code != 0) return null;

        // "#tb 0: 1/15360" gives the time base; then "stream, dts, pts, duration, size, crc", with F=0x0 on non-keyframes.
        long numerator = 0, denominator = 1;
        var times = new List<double>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("#tb 0:", StringComparison.Ordinal))
            {
                var ratio = line[6..].Split('/');
                numerator = long.Parse(ratio[0], CultureInfo.InvariantCulture);
                denominator = long.Parse(ratio[1], CultureInfo.InvariantCulture);
            }
            if (line[0] == '#' || line.Contains("F=0x0", StringComparison.Ordinal)) continue;
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3 || parts[1] != parts[2] || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts))
                return null;
            if (pts >= 0) times.Add((double)(pts * numerator) / denominator);
        }
        return numerator > 0 && times.Count > 0 ? times : null;
    }

    private async Task<List<double>> ScanKeyframesAsync(string clipPath, CancellationToken ct)
    {
        var times = new List<double>();
        if (FfprobePath is not { } ffprobe) return times;
        var psi = CreateStartInfo(ffprobe);
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", clipPath })
            psi.ArgumentList.Add(arg);
        var (code, stdout) = await RunProcessCaptureStdoutAsync(psi, ct).ConfigureAwait(false);
        if (code != 0) return times;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length > 1 && parts[1].Contains('K') &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && t >= 0)
                times.Add(t);
        }
        return times;
    }

    public async Task<string?> GenerateFilmstripAsync(string clipPath, double durationSeconds, int frameCount, bool keyframesOnly, CancellationToken ct)
    {
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null || !File.Exists(clipPath) || durationSeconds <= 0.1)
            return null;

        frameCount = Math.Clamp(frameCount, 4, 24);
        Directory.CreateDirectory(FilmstripsFolder);
        var hash = ComputeClipCacheKey(clipPath);
        var stripPath = Path.Combine(FilmstripsFolder, $"{hash}_{frameCount}.jpg");
        if (File.Exists(stripPath) && new FileInfo(stripPath).Length > 0)
            return stripPath;

        var tmpPath = stripPath + ".part.jpg";
        TryDelete(tmpPath);
        try
        {
            double fps = Math.Max(0.05, frameCount / durationSeconds);
            var fpsStr = fps.ToString("0.####", CultureInfo.InvariantCulture);
            var psi = CreateStartInfo(ffmpeg);
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            if (keyframesOnly)
            {
                // Enough keyframes for every tile: skip reading and decoding the frames between them.
                psi.ArgumentList.Add("-discard:v");
                psi.ArgumentList.Add("nokey");
                psi.ArgumentList.Add("-skip_frame");
                psi.ArgumentList.Add("nokey");
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(clipPath);
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add($"fps={fpsStr},scale=160:90:force_original_aspect_ratio=increase,crop=160:90,tile={frameCount}x1");
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("6");
            psi.ArgumentList.Add(tmpPath);

            var (code, _) = await RunProcessAsync(psi, ct).ConfigureAwait(false);
            if (code == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
            {
                File.Move(tmpPath, stripPath, overwrite: true);
                return stripPath;
            }
            TryDelete(tmpPath);
            return null;
        }
        catch
        {
            TryDelete(tmpPath);
            return null;
        }
    }

    public static double[] ReadWaveformPeaks(string wavPath, int bucketCount)
    {
        bucketCount = Math.Clamp(bucketCount, 24, 512);
        try
        {
            var bytes = File.ReadAllBytes(wavPath);
            int data = bytes.AsSpan().IndexOf("data"u8) + 8; // the samples follow the chunk's name and length
            int totalSamples = (bytes.Length - data) / 2;
            if (data < 8 || totalSamples <= 0)
                return [];

            var peaks = new double[bucketCount];
            double globalMax = 0.0;
            double samplesPerBucket = (double)totalSamples / bucketCount;

            for (int b = 0; b < bucketCount; b++)
            {
                int start = (int)Math.Floor(b * samplesPerBucket);
                int end = Math.Min(totalSamples, (int)Math.Ceiling((b + 1) * samplesPerBucket));
                int peak = 0;
                for (int s = start; s < end; s++)
                {
                    short sample = BitConverter.ToInt16(bytes, data + s * 2);
                    int abs = sample == short.MinValue ? 32768 : Math.Abs(sample);
                    if (abs > peak) peak = abs;
                }
                double norm = peak / 32768.0;
                peaks[b] = norm;
                if (norm > globalMax) globalMax = norm;
            }

            // Soft normalize so quiet mics remain clearly legible on the lane.
            if (globalMax > 0.01)
            {
                double scale = Math.Min(3.0, 0.95 / globalMax);
                for (int b = 0; b < bucketCount; b++)
                    peaks[b] = Math.Clamp(peaks[b] * scale, 0.02, 1.0);
            }
            return peaks;
        }
        catch
        {
            return [];
        }
    }

    public async Task<string?[]> ExtractAudioTracksAsync(string clipPath, IReadOnlyList<int> audioIndexes, CancellationToken ct)
    {
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null || !File.Exists(clipPath))
            return new string?[audioIndexes.Count];

        Directory.CreateDirectory(TrackCacheFolder);
        var hash = ComputeClipCacheKey(clipPath);
        static bool Usable(string path) => File.Exists(path) && new FileInfo(path).Length > 44;
        var wavs = audioIndexes.Select(index => (Index: index, Path: Path.Combine(TrackCacheFolder, $"{hash}_a{index}.wav"))).ToList();
        foreach (var wav in wavs.Where(wav => Usable(wav.Path)))
            try { File.SetLastAccessTimeUtc(wav.Path, DateTime.UtcNow); } catch { }

        var missing = wavs.Where(wav => !Usable(wav.Path)).ToList();
        if (missing.Count > 0)
        {
            static string Part(string path) => path + ".part.wav";
            try
            {
                var psi = CreateStartInfo(ffmpeg);
                foreach (var arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", clipPath })
                    psi.ArgumentList.Add(arg);
                foreach (var (index, path) in missing)
                    foreach (var arg in new[] { "-map", $"0:a:{index}", "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", Part(path) })
                        psi.ArgumentList.Add(arg);

                var (code, _) = await RunProcessAsync(psi, ct).ConfigureAwait(false);
                if (code == 0)
                    foreach (var (_, path) in missing.Where(wav => Usable(Part(wav.Path))))
                        File.Move(Part(path), path, overwrite: true);
                PruneTrackCache();
            }
            catch { }
            foreach (var (_, path) in missing) TryDelete(Part(path));
        }
        return wavs.Select(wav => Usable(wav.Path) ? wav.Path : null).ToArray();
    }

    private string ComputeClipCacheKey(string clipPath)
    {
        var fi = new FileInfo(clipPath);
        var key = $"{clipPath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
    }

    private void PruneTrackCache()
    {
        try
        {
            if (!Directory.Exists(TrackCacheFolder)) return;
            var files = new DirectoryInfo(TrackCacheFolder)
                .GetFiles("*.wav")
                .Where(f => !f.Name.Contains(".part."))
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .ToList();
            long total = 0;
            foreach (var f in files)
            {
                total += f.Length;
                if (total > MaxTrackCacheBytes)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    public static ShareExportPlan PlanShareExport(
        SharePresetInfo preset,
        int? targetMbOverride,
        double durationSeconds,
        bool hasAudio)
    {
        double duration = Math.Max(0.1, durationSeconds);

        if (preset.IsGif)
        {
            string? gifWarning = duration > 30.0
                ? "GIFs over 30s can be large — consider trimming shorter."
                : null;
            return new ShareExportPlan(
                preset,
                null,
                Math.Max(0.2, duration * 0.6),
                "480p",
                0,
                0,
                480,
                15,
                gifWarning);
        }

        int? targetMb = preset.Id switch
        {
            "discord" => Math.Clamp(targetMbOverride ?? 20, 1, 500),
            "custom" => Math.Clamp(targetMbOverride ?? 25, 2, 500),
            _ => preset.DefaultTargetMb
        };

        int videoKbps, audioKbps;
        if (targetMb.HasValue)
        {
            double budgetBytes = targetMb.Value * 1_000_000.0 * BudgetMargin;
            double totalKbps = (budgetBytes * 8.0) / (duration * 1000.0);
            if (hasAudio)
            {
                int baseAudio = totalKbps >= 1200 ? 128 : (totalKbps >= 600 ? 96 : 64);
                int maxAudio = Math.Max(0, (int)Math.Floor(totalKbps * 0.30));
                audioKbps = Math.Min(baseAudio, maxAudio);
            }
            else
            {
                audioKbps = 0;
            }
            videoKbps = (int)Math.Clamp(Math.Round(totalKbps - audioKbps), 150, preset.QualityCapKbps);
        }
        else
        {
            audioKbps = hasAudio ? 160 : 0;
            videoKbps = preset.QualityCapKbps;
        }

        int? autoHeight = videoKbps >= 3500 ? null : (videoKbps >= 1500 ? 720 : (videoKbps >= 700 ? 480 : 360));
        int? maxHeight = (preset.MaxHeight, autoHeight) switch
        {
            (int p, int a) => Math.Min(p, a),
            (int p, null) => p,
            (null, int a) => a,
            _ => null
        };
        int? maxFps = videoKbps < 1200 ? 30 : null;
        double estimatedMb = ((videoKbps + audioKbps) * 1000.0 * duration / 8.0) / 1_000_000.0;
        string? warning = videoKbps < 400
            ? "Long clip — heavy compression, consider trimming shorter."
            : null;
        string resLabel = maxHeight.HasValue ? $"{maxHeight.Value}p" : "Native";

        return new ShareExportPlan(preset, targetMb, estimatedMb, resLabel, videoKbps, audioKbps, maxHeight, maxFps, warning);
    }

    public async Task<string> ExportTrimAsync(
        string sourcePath,
        string outputPath,
        double startSeconds,
        double endSeconds,
        bool fastCopy,
        IReadOnlyList<AudioTrackInfo> audioTracks,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var ffmpeg = FfmpegPath ?? throw new FileNotFoundException("ffmpeg.exe was not found beside Flick or in FlickDev\\media\\bin.");
        if (endSeconds <= startSeconds + 0.05)
            throw new ArgumentException("Trim range is empty.");

        double duration = endSeconds - startSeconds;
        var dir = Path.GetDirectoryName(outputPath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(dir);
        var uniqueOut = FormatHelper.UniqueFilePath(dir, Path.GetFileName(outputPath));
        var partPath = Path.Combine(dir, $".flick-{Guid.NewGuid():N}.part.mp4");

        try
        {
            var psi = CreateStartInfo(ffmpeg);
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-progress");
            psi.ArgumentList.Add("pipe:1");
            psi.ArgumentList.Add("-nostats");

            if (fastCopy)
            {
                // Times are cut to whole milliseconds, which could land just before the
                // keyframe and pull in the whole group of pictures ahead of it.
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(FormatHelper.FormatFfmpegTime(startSeconds > 0 ? startSeconds + 0.002 : 0));
                psi.ArgumentList.Add("-to");
                psi.ArgumentList.Add(FormatHelper.FormatFfmpegTime(endSeconds));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(sourcePath);
                // The video is copied untouched; the tracks become one with the lane volumes,
                // since most players and sites only play the first.
                var mix = BuildAudioMixFilter(audioTracks, out var hasMix);
                if (hasMix)
                {
                    psi.ArgumentList.Add("-filter_complex");
                    psi.ArgumentList.Add(mix);
                }
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:v:0");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("copy");
                if (hasMix)
                {
                    foreach (var arg in new[] { "-map", "[aout]", "-c:a", "aac", "-b:a", "192k" }) psi.ArgumentList.Add(arg);
                }
                psi.ArgumentList.Add("-avoid_negative_ts");
                psi.ArgumentList.Add("make_zero");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                psi.ArgumentList.Add(partPath);
            }
            else
            {
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(FormatHelper.FormatFfmpegTime(startSeconds));
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(duration.ToString("0.###", CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(sourcePath);

                var audioFilter = BuildAudioMixFilter(audioTracks, out var hasAudioOutput);
                if (!string.IsNullOrEmpty(audioFilter))
                {
                    psi.ArgumentList.Add("-filter_complex");
                    psi.ArgumentList.Add(audioFilter);
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("0:v:0");
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("[aout]");
                }
                else
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("0:v:0");
                    if (!hasAudioOutput)
                        psi.ArgumentList.Add("-an");
                }

                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("veryfast");
                psi.ArgumentList.Add("-crf");
                psi.ArgumentList.Add("20");
                psi.ArgumentList.Add("-pix_fmt");
                psi.ArgumentList.Add("yuv420p");

                if (hasAudioOutput)
                {
                    psi.ArgumentList.Add("-c:a");
                    psi.ArgumentList.Add("aac");
                    psi.ArgumentList.Add("-b:a");
                    psi.ArgumentList.Add("192k");
                }

                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                psi.ArgumentList.Add(partPath);
            }

            var (code, stderr) = await RunWithProgressAsync(psi, duration, progress, ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(partPath) || new FileInfo(partPath).Length == 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                    ? $"ffmpeg exited with code {code}"
                    : stderr.Trim());
            }

            File.Move(partPath, uniqueOut, overwrite: false);
            progress?.Report(1.0);
            return uniqueOut;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    public async Task<ShareExportResult> ExportShareAsync(
        string sourcePath,
        double startSeconds,
        double endSeconds,
        IReadOnlyList<AudioTrackInfo> audioTracks,
        SharePresetInfo preset,
        int? targetMbOverride,
        string? customOutputPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var ffmpeg = FfmpegPath ?? throw new FileNotFoundException("ffmpeg.exe was not found beside Flick or in FlickDev\\media\\bin.");
        if (endSeconds <= startSeconds + 0.05)
            throw new ArgumentException("Trim range is empty.");

        double duration = endSeconds - startSeconds;
        var dir = Path.GetDirectoryName(customOutputPath ?? sourcePath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(dir);

        var targetName = customOutputPath is not null
            ? Path.GetFileName(customOutputPath)
            : $"{Path.GetFileNameWithoutExtension(sourcePath)}{preset.Suffix}.{preset.Extension}";
        var uniqueOut = FormatHelper.UniqueFilePath(dir, targetName);
        var partPath = Path.Combine(dir, $".flick-{Guid.NewGuid():N}.part.{preset.Extension}");

        try
        {
            if (preset.IsGif)
            {
                const string gifFilter = "fps=15,scale=-2:'min(480,ih)':flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3";
                var psi = CreateStartInfo(ffmpeg);
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-progress");
                psi.ArgumentList.Add("pipe:1");
                psi.ArgumentList.Add("-nostats");
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(FormatHelper.FormatFfmpegTime(startSeconds));
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(duration.ToString("0.###", CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(sourcePath);
                psi.ArgumentList.Add("-vf");
                psi.ArgumentList.Add(gifFilter);
                psi.ArgumentList.Add("-loop");
                psi.ArgumentList.Add("0");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("gif");
                psi.ArgumentList.Add(partPath);

                var (code, stderr) = await RunWithProgressAsync(psi, duration, progress, ct).ConfigureAwait(false);
                if (code != 0 || !File.Exists(partPath) || new FileInfo(partPath).Length == 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exited with code {code}" : stderr.Trim());

                var gifBytes = new FileInfo(partPath).Length;
                File.Move(partPath, uniqueOut, overwrite: false);
                progress?.Report(1.0);
                return new ShareExportResult(uniqueOut, gifBytes, $"{FormatHelper.FormatBytes(gifBytes)} · GIF 480p");
            }

            var activeAudio = audioTracks.Any(t => !t.IsMuted && t.VolumePercent > 0.5);
            var plan = PlanShareExport(preset, targetMbOverride, duration, activeAudio);

            long bytes = await RunShareEncodeAsync(ffmpeg, sourcePath, startSeconds, duration, audioTracks, plan, partPath, progress, ct).ConfigureAwait(false);

            // Single overshoot retry if encoder ran slightly hot on a size-capped preset
            if (plan.TargetMb.HasValue && bytes > plan.TargetMb.Value * 1_000_000L && plan.VideoKbps > 200)
            {
                int retryKbps = Math.Max(150, (int)Math.Round(plan.VideoKbps * (plan.TargetMb.Value * 1_000_000.0 / bytes) * 0.88));
                var retryPlan = PlanShareExport(preset, targetMbOverride, duration, activeAudio) with
                {
                    VideoKbps = retryKbps,
                    MaxFps = retryKbps < 1200 ? 30 : null
                };
                TryDelete(partPath);
                bytes = await RunShareEncodeAsync(ffmpeg, sourcePath, startSeconds, duration, audioTracks, retryPlan, partPath, progress, ct).ConfigureAwait(false);
                plan = retryPlan;
            }

            if (plan.TargetMb is int limit && bytes > limit * 1_000_000L)
                throw new InvalidOperationException($"Export exceeds {limit} MB. Shorten the clip or increase the size limit.");
            File.Move(partPath, uniqueOut, overwrite: false);
            progress?.Report(1.0);
            return new ShareExportResult(uniqueOut, bytes, $"{FormatHelper.FormatBytes(bytes)} · H.264 {plan.ResolutionLabel}");
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    private static async Task<long> RunShareEncodeAsync(
        string ffmpeg,
        string sourcePath,
        double startSeconds,
        double duration,
        IReadOnlyList<AudioTrackInfo> audioTracks,
        ShareExportPlan plan,
        string partPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var psi = CreateStartInfo(ffmpeg);
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(FormatHelper.FormatFfmpegTime(startSeconds));
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(duration.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(sourcePath);

        var vfParts = new List<string>();
        if (plan.MaxHeight.HasValue)
            vfParts.Add($"scale=-2:'min({plan.MaxHeight.Value},ih)'");
        if (plan.MaxFps.HasValue)
            vfParts.Add($"fps={plan.MaxFps.Value}");

        var audioFilter = plan.AudioKbps > 0 ? BuildAudioMixFilter(audioTracks, out var hasAudioOutput) : "";
        bool encodeAudio = plan.AudioKbps > 0 && !string.IsNullOrEmpty(audioFilter);
        if (plan.AudioKbps > 0 && audioTracks.Count == 0)
            encodeAudio = false;

        if (!string.IsNullOrEmpty(audioFilter))
        {
            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add(audioFilter);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("[aout]");
        }
        else
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            if (!encodeAudio)
                psi.ArgumentList.Add("-an");
        }

        if (vfParts.Count > 0)
        {
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add(string.Join(",", vfParts));
        }

        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("veryfast");
        psi.ArgumentList.Add("-b:v");
        psi.ArgumentList.Add($"{plan.VideoKbps}k");
        psi.ArgumentList.Add("-maxrate");
        psi.ArgumentList.Add($"{(int)(plan.VideoKbps * 1.15)}k");
        psi.ArgumentList.Add("-bufsize");
        psi.ArgumentList.Add($"{plan.VideoKbps * 2}k");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");

        if (encodeAudio)
        {
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add($"{Math.Max(32, plan.AudioKbps)}k");
        }

        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(partPath);

        var (code, stderr) = await RunWithProgressAsync(psi, duration, progress, ct).ConfigureAwait(false);
        if (code != 0 || !File.Exists(partPath) || new FileInfo(partPath).Length == 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exited with code {code}" : stderr.Trim());

        return new FileInfo(partPath).Length;
    }

    private static string BuildAudioMixFilter(IReadOnlyList<AudioTrackInfo> tracks, out bool hasAudioOutput)
    {
        var active = tracks.Where(t => !t.IsMuted && t.VolumePercent > 0.5).ToList();
        if (active.Count == 0)
        {
            hasAudioOutput = false;
            return "";
        }

        hasAudioOutput = true;
        var sb = new StringBuilder();
        var labels = new List<string>();
        for (int i = 0; i < active.Count; i++)
        {
            var t = active[i];
            var vol = (t.VolumePercent / 100.0).ToString("0.###", CultureInfo.InvariantCulture);
            var label = $"a{i}";
            sb.Append($"[0:a:{t.AudioIndex}]volume={vol}[{label}];");
            labels.Add($"[{label}]");
        }

        if (active.Count == 1)
        {
            sb.Append($"{labels[0]}aformat=sample_rates=48000:channel_layouts=stereo[aout]");
        }
        else
        {
            sb.Append($"{string.Concat(labels)}amix=inputs={active.Count}:duration=longest:normalize=0,aformat=sample_rates=48000:channel_layouts=stereo[aout]");
        }
        return sb.ToString();
    }

    private static ProcessStartInfo CreateStartInfo(string exePath) => new()
    {
        FileName = exePath,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static void LowerPriority(Process proc)
    {
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
    }

    private static async Task<(int ExitCode, string Stderr)> RunProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {psi.FileName}");
        LowerPriority(proc);
        using var reg = ct.Register(() => TryKill(proc));
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, stderr);
    }

    private static async Task<(int ExitCode, string Stdout)> RunProcessCaptureStdoutAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {psi.FileName}");
        LowerPriority(proc);
        using var reg = ct.Register(() => TryKill(proc));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        return (proc.ExitCode, stdout);
    }

    private static async Task<(int ExitCode, string Stderr)> RunWithProgressAsync(
        ProcessStartInfo psi,
        double totalSeconds,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {psi.FileName}");
        LowerPriority(proc);
        using var reg = ct.Register(() => TryKill(proc));

        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is string line)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) &&
                totalSeconds > 0)
            {
                double pct = Math.Clamp((us / 1_000_000.0) / totalSeconds, 0.0, 0.99);
                progress?.Report(pct);
            }
        }
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, stderr);
    }

    private static double ParseFrameRate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return num / den;
        }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
