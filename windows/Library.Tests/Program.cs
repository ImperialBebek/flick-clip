using System.Diagnostics;
using Flick.App.Models;
using Flick.App.Services;

static void Check(bool ok, string operation)
{
    if (!ok) throw new Exception(operation);
    Console.WriteLine($"Passed {operation}");
}

var folder = Directory.CreateTempSubdirectory("Flick-Editor-");
try
{
    var library = new ClipLibraryService();
    var media = new FfmpegService();
    var source = Path.Combine(folder.FullName, "Demo_2026-01-01_101010.mp4");
    var info = new ProcessStartInfo(media.FfmpegPath!) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30",
        "-f", "lavfi", "-i", "sine=frequency=330", "-f", "lavfi", "-i", "sine=frequency=660",
        "-map","0:v","-map","1:a","-map","2:a","-c:v","libx264","-g","30","-t","4",source })
        info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    await process.WaitForExitAsync();
    Check(process.ExitCode == 0, "generate synthetic clip");
    var item = library.ListClips(folder.FullName, "newest").Single();
    ClipLibraryService.ToggleFavorite(folder.FullName, item.FileName);
    source = ClipLibraryService.RenameClip(folder.FullName, item, "Sample 01");
    item = library.ListClips(folder.FullName, "newest").Single();
    Check(item.IsFavorite && item.FilePath == source, "rename preserves favorite");
    var batch = library.StageForTrash([source]);
    Check(!File.Exists(source) && library.RestoreBatch(batch) == 1 && File.Exists(source), "undo delete");
    var ct = CancellationToken.None;
    var probe = await media.ProbeClipAsync(source, ct) ?? throw new Exception("probe");
    Check(probe.AudioTracks.Count == 2, "probe separate tracks");
    var keys = await media.GetKeyframesAsync(source, ct);
    Check(keys.Count == 4 && FfmpegService.SnapStartToKeyframe(keys, 1.4) == 1, "keyframe snapping");
    var plain = Path.Combine(folder.FullName, "plain.mkv"); // not .mp4, so the library ignores it
    var plainInfo = new ProcessStartInfo(media.FfmpegPath!) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-v", "error", "-i", source, "-map", "0:v", "-c:v", "libx264", "-g", "30", "-bf", "0", "-f", "mp4", plain })
        plainInfo.ArgumentList.Add(arg);
    using (var remake = Process.Start(plainInfo)!) await remake.WaitForExitAsync();
    keys = await media.GetKeyframesAsync(plain, ct);
    Check(keys.SequenceEqual([0, 1, 2, 3]), "keyframes without reordered frames");
    var wavs = await media.ExtractAudioTracksAsync(source, [0, 1], ct);
    Check(wavs.All(File.Exists), "extract every track in one pass");
    var waves = FfmpegService.ReadWaveformPeaks(wavs[1]!, 160);
    Check(waves.Length == 160 && waves.Max() > 0.05, "waveform");
    var existing = Path.Combine(folder.FullName, ".keep.mp4.part.mp4");
    File.WriteAllText(existing, "preserve");
    await media.ExportTrimAsync(source, Path.Combine(folder.FullName, "keep.mp4"), 1, 3, true, probe.AudioTracks, null, ct);
    Check(File.ReadAllText(existing) == "preserve", "export preserves unrelated temporary files");
    var copy = await media.ExportTrimAsync(source, source, 1, 3, true, probe.AudioTracks, null, ct);
    Check(copy != source && (await media.ProbeClipAsync(copy, ct))?.AudioTracks.Count == 1, "non-destructive fast trim");
    probe.AudioTracks[0].VolumePercent = 150;
    var mixed = await media.ExportTrimAsync(source, source, 1.1, 3.1, false, probe.AudioTracks, null, ct);
    Check(await media.ProbeClipAsync(mixed, ct) is { AudioTracks.Count: 1, DurationSeconds: > 1.9 and < 2.1 }, "mixed precise trim");
    foreach (var preset in SharePresetInfo.All)
    {
        var export = await media.ExportShareAsync(source, 0, 2, probe.AudioTracks, preset, null, null, null, ct);
        Check(export.Bytes > 0 && File.Exists(export.OutputPath), $"export {preset.Id}");
    }
    var clips = library.ListClips(folder.FullName, "newest");
    foreach (var clip in clips.Skip(1)) clip.Modified = DateTimeOffset.UtcNow.AddDays(-10);
    var plan = ClipLibraryService.BuildCleanupPlan(clips, 1, 0);
    Check(plan.Count == clips.Count - 2 && !plan.Any(c => c.IsFavorite || c == clips[0]), "retention protects newest and favorites");
}
finally { folder.Delete(recursive: true); }
