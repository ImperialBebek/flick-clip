using System.Diagnostics;
using Flick.App.Helpers;
using Flick.App.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Flick.App.Services;

public sealed class ClipLibraryService
{
    private const string FavoritesFileName = ".favorites";
    private readonly string _undoStagingFolder = Path.Combine(SettingsStore.AppDataFolder, "trash-undo");
    private readonly List<List<PendingTrashItem>> _pendingTrash = [];
    private readonly object _trashLock = new();

    public IReadOnlyList<ClipItem> ListClips(string folder, string sortOrder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return [];

        var favorites = LoadFavorites(folder);
        var items = new List<ClipItem>();

        // The directory listing already carries sizes and dates; asking per file is slow on a hard disk.
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (info.Length == 0)
                    continue;
                if (info.Name.StartsWith('.'))
                    continue;

                var stem = Path.GetFileNameWithoutExtension(info.Name);
                var (gameKey, title, isExported) = FormatHelper.ParseClipStem(stem);

                items.Add(new ClipItem
                {
                    FilePath = info.FullName,
                    FileName = info.Name,
                    Title = title,
                    GameKey = gameKey,
                    IsExported = isExported,
                    IsFavorite = favorites.Contains(info.Name),
                    Bytes = info.Length,
                    Modified = info.LastWriteTimeUtc
                });
            }
            catch
            {
                // Skip unreadable/locked files.
            }
        }

        return SortClips(items, sortOrder);
    }

    public static IReadOnlyList<ClipItem> SortClips(IEnumerable<ClipItem> clips, string sortOrder) => sortOrder switch
    {
        "oldest" => clips.OrderBy(c => c.Modified).ToList(),
        "largest" => clips.OrderByDescending(c => c.Bytes).ThenByDescending(c => c.Modified).ToList(),
        "longest" => clips.OrderByDescending(c => c.DurationSeconds ?? 0).ThenByDescending(c => c.Modified).ToList(),
        _ => clips.OrderByDescending(c => c.Modified).ToList()
    };

    public const string AllClipsKey = "__all__";
    public const string FavoritesKey = "__fav__";

    public static IReadOnlyList<GameGroupItem> BuildGameGroups(IReadOnlyList<ClipItem> clips)
    {
        var groups = new List<GameGroupItem>
        {
            new() { Key = AllClipsKey, Label = "All clips", Glyph = "\uE8B2", Count = clips.Count, IsSpecial = true },
            new() { Key = FavoritesKey, Label = "Favorites", Glyph = "\uE734", Count = clips.Count(c => c.IsFavorite), IsSpecial = true }
        };

        var byGame = clips
            .GroupBy(c => c.GameKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => new GameGroupItem
            {
                Key = g.Key,
                Label = g.First().Title,
                Glyph = g.Key.Equals("clip", StringComparison.OrdinalIgnoreCase) ? "\uE714" : "\uE7FC",
                Count = g.Count()
            })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase);

        groups.AddRange(byGame);
        return groups;
    }

    public static HashSet<string> LoadFavorites(string folder)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(folder, FavoritesFileName);
        if (!File.Exists(path))
            return set;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    set.Add(trimmed);
            }
        }
        catch { }
        return set;
    }

    public static void SaveFavorites(string folder, HashSet<string> favorites)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, FavoritesFileName);
            var sorted = favorites.OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
            File.WriteAllLines(path, sorted);
        }
        catch { }
    }

    public static bool ToggleFavorite(string folder, string fileName)
    {
        var favs = LoadFavorites(folder);
        bool on = !favs.Remove(fileName);
        if (on)
            favs.Add(fileName);
        SaveFavorites(folder, favs);
        return on;
    }

    public static string RenameClip(string folder, ClipItem clip, string newStem)
    {
        var sanitized = FormatHelper.SanitizeFileName(newStem);
        if (string.IsNullOrWhiteSpace(sanitized))
            throw new ArgumentException("File name cannot be empty.");

        var newFileName = sanitized.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            ? sanitized
            : sanitized + ".mp4";
        var destPath = Path.Combine(folder, newFileName);

        if (string.Equals(clip.FilePath, destPath, StringComparison.OrdinalIgnoreCase))
            return clip.FilePath;

        if (File.Exists(destPath))
            throw new IOException($"A clip named \"{newFileName}\" already exists.");

        File.Move(clip.FilePath, destPath);

        // Preserve favorite status under new filename
        var favs = LoadFavorites(folder);
        if (favs.Remove(clip.FileName))
        {
            favs.Add(newFileName);
            SaveFavorites(folder, favs);
        }
        return destPath;
    }

    /// <summary>
    /// Computes clips eligible for automatic cleanup (matches Linux cleanup_plan:
    /// never touches favorites or the newest clip).
    /// </summary>
    public static List<ClipItem> BuildCleanupPlan(IReadOnlyList<ClipItem> clips, int cleanupDays, int cleanupGb)
    {
        if (clips.Count == 0 || (cleanupDays <= 0 && cleanupGb <= 0))
            return [];

        var newest = clips.OrderByDescending(c => c.Modified).First();
        bool IsEligible(ClipItem c) =>
            !ReferenceEquals(c, newest) && !string.Equals(c.FilePath, newest.FilePath, StringComparison.OrdinalIgnoreCase) && !c.IsFavorite;

        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ClipItem>();

        if (cleanupDays > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-cleanupDays);
            foreach (var c in clips)
            {
                if (c.Modified < cutoff && IsEligible(c) && gone.Add(c.FilePath))
                    result.Add(c);
            }
        }

        if (cleanupGb > 0)
        {
            long cap = cleanupGb * 1_000_000_000L;
            long total = clips.Where(c => !gone.Contains(c.FilePath)).Sum(c => c.Bytes);
            var oldestFirst = clips.Where(c => !gone.Contains(c.FilePath) && IsEligible(c)).OrderBy(c => c.Modified);
            foreach (var c in oldestFirst)
            {
                if (total <= cap)
                    break;
                total = Math.Max(0, total - c.Bytes);
                if (gone.Add(c.FilePath))
                    result.Add(c);
            }
        }

        return result;
    }

    /// <summary>
    /// Stages clips briefly for instant 6-second Undo, then commits them to the Windows Recycle Bin.
    /// </summary>
    public List<PendingTrashItem> StageForTrash(IEnumerable<string> clipPaths)
    {
        Directory.CreateDirectory(_undoStagingFolder);
        var batch = new List<PendingTrashItem>();

        foreach (var path in clipPaths)
        {
            if (!File.Exists(path))
                continue;

            var fileName = Path.GetFileName(path);
            var staged = Path.Combine(_undoStagingFolder, $"{Guid.NewGuid():N}_{fileName}");
            try
            {
                File.Move(path, staged);
                batch.Add(new PendingTrashItem
                {
                    OriginalPath = path,
                    StagedPath = staged,
                    FileName = fileName
                });
            }
            catch
            {
                // Fallback directly to Recycle Bin if cross-volume move fails.
                NativeMethods.SendToRecycleBin(path);
            }
        }

        if (batch.Count > 0)
        {
            lock (_trashLock)
                _pendingTrash.Add(batch);
        }
        return batch;
    }

    public int RestoreBatch(List<PendingTrashItem> batch)
    {
        lock (_trashLock)
            _pendingTrash.Remove(batch);

        int restored = 0;
        foreach (var item in batch)
        {
            if (!File.Exists(item.StagedPath))
                continue;

            var dir = Path.GetDirectoryName(item.OriginalPath) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(dir);
            var target = File.Exists(item.OriginalPath)
                ? FormatHelper.UniqueFilePath(dir, item.FileName)
                : item.OriginalPath;
            try
            {
                File.Move(item.StagedPath, target);
                restored++;
            }
            catch { }
        }
        return restored;
    }

    public void CommitBatchToRecycleBin(List<PendingTrashItem> batch)
    {
        bool removed;
        lock (_trashLock)
            removed = _pendingTrash.Remove(batch);

        if (!removed)
            return;

        foreach (var item in batch)
        {
            if (File.Exists(item.StagedPath))
                NativeMethods.SendToRecycleBin(item.StagedPath);
        }
    }

    public void FlushAllPendingToRecycleBin()
    {
        List<List<PendingTrashItem>> all;
        lock (_trashLock)
        {
            all = [.. _pendingTrash];
            _pendingTrash.Clear();
        }
        foreach (var batch in all)
        {
            foreach (var item in batch)
            {
                if (File.Exists(item.StagedPath))
                    NativeMethods.SendToRecycleBin(item.StagedPath);
            }
        }
    }

    public static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folder}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void RevealInExplorer(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir)) OpenFolder(dir);
                return;
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{filePath}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenExternalPlayer(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static async Task<bool> CopyFileToClipboardAsync(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            pkg.SetStorageItems([file]);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
