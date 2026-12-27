using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Flick;

internal sealed record Game(uint ProcessId, IntPtr Window, string Name);

/// <summary>
/// Recognises games by where they are installed (Steam, Epic, GOG, Xbox), by
/// Windows' own game list, or by running in exclusive fullscreen.
/// </summary>
internal sealed partial class Games
{
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "steam", "steamwebhelper", "epicgameslauncher", "galaxyclient", "battle.net", "riotclientux",
        "eadesktop", "upc", "xboxpcapp", "gamebar", "chrome", "msedge", "firefox", "brave", "opera", "vlc", "mpv",
        "discord", "obs64", "flick", "wallpaper32", "wallpaper64", "vrmonitor", "crashreportclient",
        "eosoverlayrenderer-win64-shipping", "unrealcefsubprocess", "unrealeditor", "fortnitebootstrapper",
        "fortniteclient-win64-shipping_eac_eos", "fortniteclient-win64-shipping_be",
    };

    [GeneratedRegex("\"(name|installdir|path)\"\\s+\"((?:\\\\.|[^\"\\\\])*)\"")]
    private static partial Regex ValveField();

    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);
    private List<(string Folder, string Name)> _installed = [];
    private HashSet<string> _windowsGames = new(StringComparer.OrdinalIgnoreCase);
    private long _scanned;
    private Game? _current;
    private readonly Dictionary<uint, string?> _protected = new();

    /// <summary>
    /// The focused game, else the one already being followed while it runs,
    /// else any game with a window.
    /// </summary>
    public Game? Detect()
    {
        Scan();
        var focused = GetForegroundWindow();
        var current = _current is { } c && IsWindow(c.Window) && IsWindowVisible(c.Window) ? c : null;
        if (From(focused, IsFullscreenD3D()) is { } game)
        {
            // A dialog or console of the followed game must not take its place.
            if (current?.ProcessId == game.ProcessId && Area(game.Window) < Area(current.Window)) return current;
            return _current = game;
        }
        if (current != null) return current;
        Game? found = null;
        EnumWindows((window, _) =>
        {
            found = From(window, false);
            return found == null;
        }, IntPtr.Zero);
        return _current = found;
    }

    public bool IsGame(uint processId) =>
        processId == _current?.ProcessId || (Processes.PathOf(processId) is { } path && NameOf(path) != null);

    /// <summary>For anti-cheat that hides a game's path from us.</summary>
    private string? ProtectedName(uint processId)
    {
        // Elevated windows hide their path too; don't list processes for them every second.
        if (!_protected.TryGetValue(processId, out var name))
            _protected[processId] = name = Processes.Snapshot().TryGetValue(processId, out var process)
                && process.Name.Equals("FortniteClient-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ? "Fortnite" : null;
        return name;
    }

    public static bool Exists(IntPtr window) => IsWindow(window);

    public static bool IsMinimized(IntPtr window) => IsIconic(window);

    public static (int Width, int Height) ClientSize(IntPtr window) =>
        GetClientRect(window, out var r) ? (r.Right - r.Left, r.Bottom - r.Top) : (0, 0);

    private static long Area(IntPtr window)
    {
        var (width, height) = ClientSize(window);
        return (long)width * height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);

    private Game? From(IntPtr window, bool exclusiveFullscreen)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window)) return null;
        GetWindowThreadProcessId(window, out var processId);
        if (processId == Environment.ProcessId) return null;
        // Tool windows and hidden helpers are not the game's picture.
        if (!IsMinimized(window) && ClientSize(window) is var (width, height) && (width < 200 || height < 150)) return null;
        if (Processes.PathOf(processId) is not { } path)
            return ProtectedName(processId) is { } known ? new Game(processId, window, known) : null;
        var name = NameOf(path);
        if (name == null && exclusiveFullscreen && !NotGames.Contains(Path.GetFileNameWithoutExtension(path)))
            name = ProductName(path);
        return name == null ? null : new Game(processId, window, name);
    }

    /// <summary>The game's display name, or null if the executable isn't a known game.</summary>
    internal string? NameOf(string path)
    {
        if (_names.TryGetValue(path, out var cached)) return cached;
        var exe = Path.GetFileNameWithoutExtension(path);
        string? name = null;
        if (!NotGames.Contains(exe) && !exe.Contains("launcher", StringComparison.OrdinalIgnoreCase))
        {
            name = _installed.FirstOrDefault(g => path.StartsWith(g.Folder, StringComparison.OrdinalIgnoreCase)).Name;
            name ??= EpicFolderName(path) ?? FolderName(path, @"\steamapps\common\") ?? FolderName(path, @"\XboxGames\");
            if (name == null && _windowsGames.Contains(path)) name = ProductName(path);
        }
        return _names[path] = name;
    }

    internal static string? FolderName(string path, string marker)
    {
        var at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var rest = path[(at + marker.Length)..];
        var end = rest.IndexOf('\\');
        return end <= 0 ? null : rest[..end];
    }

    /// <summary>
    /// Epic marks every install root with a .egstore folder. The new launcher
    /// writes no manifests, so this is the only record; the folder is the name.
    /// </summary>
    internal static string? EpicFolderName(string path)
    {
        for (var folder = Path.GetDirectoryName(path); folder != null; folder = Path.GetDirectoryName(folder))
            if (Directory.Exists(Path.Combine(folder, ".egstore"))) return Path.GetFileName(folder);
        return null;
    }

    internal static Dictionary<string, string> ValveFields(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ValveField().Matches(text))
            fields.TryAdd(m.Groups[1].Value, m.Groups[2].Value.Replace(@"\\", @"\"));
        return fields;
    }

    private static string ProductName(string path)
    {
        try
        {
            var product = FileVersionInfo.GetVersionInfo(path).ProductName?.Trim();
            if (!string.IsNullOrEmpty(product) && !product.Contains("Unreal", StringComparison.OrdinalIgnoreCase)) return product;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>Reads the launchers' install lists, at most once a minute.</summary>
    private void Scan()
    {
        if (_scanned != 0 && Clock.Now() - _scanned < 60 * Clock.PerSecond) return;
        _scanned = Clock.Now();
        var installed = new List<(string, string)>();
        foreach (var scan in new Action<List<(string, string)>>[] { Steam, Epic, Gog })
        {
            try { scan(installed); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
            {
                Trace.TraceWarning($"game library scan: {e.Message}");
            }
        }
        _installed = installed;
        _windowsGames = WindowsGames();
        _names.Clear();
        _protected.Clear();
    }

    private static void Steam(List<(string, string)> games)
    {
        var root = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\');
        if (root == null) return;
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        var list = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        if (File.Exists(list))
        {
            foreach (Match m in ValveField().Matches(File.ReadAllText(list)))
                if (m.Groups[1].Value == "path") libraries.Add(m.Groups[2].Value.Replace(@"\\", @"\"));
        }
        foreach (var library in libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var fields = ValveFields(File.ReadAllText(manifest));
                if (!fields.TryGetValue("name", out var name) || !fields.TryGetValue("installdir", out var folder)) continue;
                if (name.StartsWith("Steamworks", StringComparison.Ordinal) || name == "Wallpaper Engine" || name == "SteamVR") continue;
                games.Add((Path.Combine(apps, "common", folder) + "\\", name));
            }
        }
    }

    private static void Epic(List<(string, string)> games)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.item"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            if (json.RootElement.TryGetProperty("DisplayName", out var name)
                && json.RootElement.TryGetProperty("InstallLocation", out var location)
                && location.GetString() is { Length: > 3 } path)
                games.Add((path.Replace('/', '\\').TrimEnd('\\') + "\\", name.GetString() ?? ""));
        }
    }

    private static void Gog(List<(string, string)> games)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        foreach (var id in key?.GetSubKeyNames() ?? [])
        {
            using var game = key!.OpenSubKey(id);
            if (game?.GetValue("path") is string { Length: > 3 } path && game.GetValue("gameName") is string name)
                games.Add((path.TrimEnd('\\') + "\\", name));
        }
    }

    /// <summary>Executables Windows itself has marked as games (what Game Bar uses).</summary>
    private static HashSet<string> WindowsGames()
    {
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
        foreach (var id in key?.GetSubKeyNames() ?? [])
        {
            using var child = key!.OpenSubKey(id);
            if (child?.GetValue("MatchedExeFullPath") is string path) games.Add(path);
        }
        return games;
    }

    private static bool IsFullscreenD3D() => SHQueryUserNotificationState(out var state) == 0 && state == 3;

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
