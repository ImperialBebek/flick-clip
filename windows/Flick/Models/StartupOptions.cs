namespace Flick.App.Models;

public sealed class StartupOptions
{
    public bool StartInBackground { get; init; }
    public bool OpenLibrary { get; init; } = true;
    public bool ReselectMonitor { get; init; }
    public bool TestSource { get; init; }
    public bool NoHotkey { get; init; }
    public bool Headless { get; init; }
    public string? OpenClipPath { get; init; }
    public string? HotkeyOverride { get; init; }
    public Action<AppSettings>? ApplyOverrides { get; init; }
}
