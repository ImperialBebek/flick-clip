using System.Text.Json;
using Flick.App;
using Flick.App.Models;

static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Test failed.");
}

var defaults = new AppSettings().ToRecorderSettings();
Check(defaults.MonitorIndex == -1 && defaults.MaxHeight == 1080 && defaults.Seconds == 60 && defaults.Fps == 60);
Check(defaults.Microphone && defaults.SystemAudio && !defaults.PerAppAudio);
Check(defaults.PauseWithoutGame); // launching records games, never the bare desktop
var window = new AppSettings();
CommandLine.Parse(["--game-window"]).Apply(window);
Check(window.GameWindow);
CommandLine.Parse(["--monitor", "auto"]).Apply(window);
Check(!window.GameWindow && window.MonitorIndex == -1);
var run = CommandLine.Parse(["run", "-d", "120", "-e", "amf", "-f", "144", "--mic", "none", "-a", "auto",
    "--monitor", "1", "--resolution", "native", "--headless", "--no-hotkey"]);
var settings = new AppSettings();
run.Startup.ApplyOverrides!(settings);
Check(run.Startup.Headless && run.Startup.NoHotkey);
Check(settings is { Seconds: 120, Encoder: "h264_amf", Fps: 144, Microphone: false, PerAppAudio: true, MonitorIndex: 1, MaxHeight: 0 });
Check(CommandLine.Parse(["save", "--last", "12"]).LastSeconds == 12);
foreach (string bad in new[] { "save --last 0", "save --last 601", "--fps -1", "--output", "--encoder unknown", "pause save" })
{
    try { CommandLine.Parse(bad.Split(' ')); throw new Exception($"Accepted {bad}"); }
    catch (ArgumentException) { }
}
using var data = JsonDocument.Parse("""
    {"tag_name":"v1.2.3","assets":[{"name":"flick-win-x64.zip","browser_download_url":"https://github.com/ImperialBebek/flick-clip/releases/download/v1.2.3/flick-win-x64.zip"}]}
    """);
Check(Updates.ReadRelease(data.RootElement, new Version(1,2,2))?.Version == new Version(1,2,3));
Check(Updates.ReadRelease(data.RootElement, new Version(1,2,3)) is null);
var folder = Directory.CreateTempSubdirectory("FlickShortcut-");
try
{
    string link = Path.Combine(folder.FullName, "Flick.lnk");
    string old = Environment.ProcessPath!;
    string next = Path.Combine(folder.FullName, "next.exe");
    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
    dynamic shortcut = shell.CreateShortcut(link);
    shortcut.TargetPath = old;
    shortcut.Save();
    Check(!Updates.RetargetShortcut(link, next, old));
    Check(Updates.RetargetShortcut(link, old, next));
    Check((string)shell.CreateShortcut(link).TargetPath == next);
    foreach (var file in new[] { "Flick.exe", "Flick.dll", "Flick.Recorder.dll", "Flick.pri", "App.xbf", "ffmpeg.exe" })
        File.WriteAllText(Path.Combine(folder.FullName, file), "");
    Check(Updates.MissingFile(folder.FullName) == "ffprobe.exe");
    File.WriteAllText(Path.Combine(folder.FullName, "ffprobe.exe"), "");
    Check(Updates.MissingFile(folder.FullName) is null);
    // With a build folder as argument, a real package has to pass the updater too.
    if (args.Length > 0) Check(Updates.MissingFile(args[0]) is null);
}
finally { folder.Delete(true); }
Console.WriteLine("Defaults, command routing, option validation and release filtering passed.");
