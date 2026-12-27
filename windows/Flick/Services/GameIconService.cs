using System.Text.RegularExpressions;
using Flick.App.Helpers;
using Microsoft.Win32;

namespace Flick.App.Services;

/// <summary>
/// Resolves local Steam game icons from installed manifests and librarycache.
/// Zero network access, cached in memory after first scan.
/// </summary>
public sealed partial class GameIconService
{
    private readonly object _lock = new();
    private Dictionary<string, string>? _iconsByKey;

    public string? FindIconPath(string gameKey, string title)
    {
        if (string.IsNullOrWhiteSpace(gameKey) ||
            gameKey.Equals("clip", StringComparison.OrdinalIgnoreCase) ||
            gameKey.StartsWith("__", StringComparison.Ordinal))
        {
            return null;
        }

        EnsureLoaded();
        lock (_lock)
        {
            if (_iconsByKey is null || _iconsByKey.Count == 0)
                return null;

            foreach (var candidate in new[] { NormalizeKey(gameKey), NormalizeKey(title) })
            {
                if (!string.IsNullOrEmpty(candidate) && _iconsByKey.TryGetValue(candidate, out var path) && File.Exists(path))
                    return path;
            }
        }
        return null;
    }

    public void Invalidate()
    {
        lock (_lock)
            _iconsByKey = null;
    }

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_iconsByKey is not null)
                return;
            _iconsByKey = ScanSteamIcons();
        }
    }

    private static Dictionary<string, string> ScanSteamIcons()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? steamPath = ReadSteamPath();
            if (string.IsNullOrWhiteSpace(steamPath) || !Directory.Exists(steamPath))
                return map;

            var libraryCache = Path.Combine(steamPath, "appcache", "librarycache");
            var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };

            var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                var vdfText = File.ReadAllText(vdfPath);
                foreach (Match m in PathVdfRegex().Matches(vdfText))
                {
                    var folder = m.Groups[1].Value.Replace(@"\\", @"\");
                    if (Directory.Exists(folder))
                        libraryFolders.Add(folder);
                }
            }

            foreach (var lib in libraryFolders)
            {
                var steamApps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamApps))
                    continue;

                foreach (var acf in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var text = File.ReadAllText(acf);
                        var idMatch = AppIdRegex().Match(text);
                        var nameMatch = NameRegex().Match(text);
                        if (!idMatch.Success || !nameMatch.Success)
                            continue;

                        var appId = idMatch.Groups[1].Value;
                        var name = nameMatch.Groups[1].Value;
                        var icon = FindCachedSteamIcon(libraryCache, appId);
                        if (icon is null)
                            continue;

                        var normName = NormalizeKey(name);
                        var normSlug = NormalizeKey(FormatHelper.Slug(name));
                        if (!string.IsNullOrEmpty(normName))
                            map.TryAdd(normName, icon);
                        if (!string.IsNullOrEmpty(normSlug))
                            map.TryAdd(normSlug, icon);
                    }
                    catch { }
                }
            }
        }
        catch { }
        return map;
    }

    private static string? ReadSteamPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: false);
            if (key?.GetValue("SteamPath") is string p && !string.IsNullOrWhiteSpace(p))
                return p.Replace('/', Path.DirectorySeparatorChar);
        }
        catch { }
        return null;
    }

    private static string? FindCachedSteamIcon(string libraryCache, string appId)
    {
        if (!Directory.Exists(libraryCache))
            return null;

        string[] candidates =
        [
            Path.Combine(libraryCache, $"{appId}_icon.jpg"),
            Path.Combine(libraryCache, $"{appId}_icon.png"),
            Path.Combine(libraryCache, appId, "icon.jpg"),
            Path.Combine(libraryCache, appId, "icon.png"),
            Path.Combine(libraryCache, $"{appId}_header.jpg"),
            Path.Combine(libraryCache, appId, "header.jpg")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }
        // Current Steam clients name the icon after its SHA-1.
        var folder = Path.Combine(libraryCache, appId);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.jpg").FirstOrDefault(f => HashNameRegex().IsMatch(Path.GetFileName(f)))
            : null;
    }

    [GeneratedRegex("^[0-9a-f]{40}\\.jpg$", RegexOptions.IgnoreCase)]
    private static partial Regex HashNameRegex();

    private static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        Span<char> buf = stackalloc char[value.Length];
        int len = 0;
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c))
                buf[len++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..len]);
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex PathVdfRegex();

    [GeneratedRegex("\"appid\"\\s+\"(\\d+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AppIdRegex();

    [GeneratedRegex("\"name\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex NameRegex();
}
