using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Flick.App;

internal static class Updates
{
    internal const string Releases = "https://github.com/ImperialBebek/flick-clip/releases";
    const string Api = "https://api.github.com/repos/ImperialBebek/flick-clip/releases/latest";
    const string Package = "flick-win-x64.zip";
    public static Version Current => Assembly.GetExecutingAssembly().GetName().Version!;
    internal record Release(Version Version, Uri Url, string? Digest);

    internal static Release? ReadRelease(JsonElement root, Version current)
    {
        if (!Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v'), out var version)
            || version <= current) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Package) continue;
            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            if (!url.AbsoluteUri.StartsWith(Releases + "/download/", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected release location.");
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            return new Release(version, url, digest);
        }
        return null;
    }

    static HttpClient Client()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Flick-Windows/{Current}");
        return client;
    }

    public static async Task<Release?> CheckAsync()
    {
        using var client = Client();
        using var query = new HttpRequestMessage(HttpMethod.Get, Api);
        if (Environment.GetEnvironmentVariable("FLICK_GITHUB_TOKEN") is { Length: > 0 } token)
            query.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var response = await client.SendAsync(query, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        return ReadRelease(json.RootElement, Current);
    }

    public static async Task CheckDailyAsync(string dataFolder, Action<string> notify)
    {
        try
        {
            string marker = Path.Combine(dataFolder, "last-update-check");
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromDays(1)) return;
            Directory.CreateDirectory(dataFolder);
            await File.WriteAllTextAsync(marker, "");
            if (await CheckAsync() is { } release)
                notify($"Flick {release.Version} is available. Run Flick update to install.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
            or OperationCanceledException or JsonException or InvalidDataException or FormatException or KeyNotFoundException)
        {
            // A failed optional check must never interrupt capture.
        }
    }

    public static async Task<string> InstallAsync(Release release)
    {
        if (release.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:"))
            throw new InvalidDataException("The release has no SHA-256 digest.");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Flick");
        Directory.CreateDirectory(root);
        string destination = Path.Combine(root, release.Version.ToString());
        string staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
        string zip = staging + ".zip";
        try
        {
            using var client = Client();
            await using (var stream = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                await using var download = await client.GetStreamAsync(release.Url);
                await download.CopyToAsync(stream);
                stream.Position = 0;
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream));
                if (!actual.Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Release verification failed.");
            }
            ZipFile.ExtractToDirectory(zip, staging);
            if (MissingFile(staging) is { } missing) throw new InvalidDataException($"Missing {missing}.");
            Directory.Move(staging, destination);
            return Path.Combine(destination, "Flick.exe");
        }
        finally
        {
            File.Delete(zip);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    // Only what every version needs: naming pages here would block updating to a release that drops one.
    internal static string? MissingFile(string folder) =>
        new[] { "Flick.exe", "Flick.dll", "Flick.Recorder.dll", "Flick.pri", "App.xbf", "ffmpeg.exe", "ffprobe.exe" }
            .FirstOrDefault(file => !File.Exists(Path.Combine(folder, file)));

    // Only replace links belonging to this installation. A portable copy
    // must not take over an unrelated installation or opt into auto-start.
    internal static bool RetargetShortcut(string path, string previous, string installed)
    {
        if (!File.Exists(path)) return false;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        dynamic shortcut = shell.CreateShortcut(path);
        if (!string.Equals((string)shortcut.TargetPath, previous, StringComparison.OrdinalIgnoreCase))
            return false;
        shortcut.TargetPath = installed;
        shortcut.WorkingDirectory = Path.GetDirectoryName(installed);
        shortcut.Save();
        return true;
    }

    internal static void SwitchInstallation(string installed)
    {
        if (Environment.ProcessPath is not { } previous) return;
        var menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        RetargetShortcut(Path.Combine(menu, "Flick.lnk"), previous, installed);
        using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (run?.GetValue("Flick") is string entry &&
            entry.Equals($"\"{previous}\" --background", StringComparison.OrdinalIgnoreCase))
            run.SetValue("Flick", $"\"{installed}\" --background");
    }
}
