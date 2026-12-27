using System.Text.Json.Serialization;
using Flick.App.Helpers;

namespace Flick.App.Models;

public sealed class ExtraHotkeyBinding
{
    public string Combo { get; set; } = "";
    public int Seconds { get; set; } = 15;
    [JsonIgnore]
    public string DisplayLabel => $"{FormatHelper.FormatHotkeyDisplay(Combo)} · last {Seconds}s";
}

public sealed class AppSettings
{
    // --- Recorder contract settings (Flick.RecorderSettings) ---
    public int MonitorIndex { get; set; } = -1; // -1 = follow active/game monitor
    public bool GameWindow { get; set; } // true = game-window-only capture (distinct from auto game monitor)
    public int MaxHeight { get; set; } = 1080; // 0 = native, 1440, 1080, 720
    public string Codec { get; set; } = "auto"; // auto, av1, h264
    public string MicDevice { get; set; } = ""; // endpoint ID or empty for system default
    public bool PerAppAudio { get; set; }
    public bool TrackGame { get; set; } = true;
    public bool TrackVoice { get; set; } = true;
    public bool TrackOther { get; set; }
    public bool PauseWithoutGame { get; set; } = true; // never buffer the desktop unless asked
    public bool TestSource { get; set; }
    public string FileTemplate { get; set; } = FormatHelper.DefaultTemplate;
    public int Seconds { get; set; } = 60;
    public int Fps { get; set; } = 60;
    public int BitrateMbps { get; set; } = 12;
    public string Encoder { get; set; } = "auto"; // auto, h264_amf, h264_nvenc, h264_qsv
    public bool SystemAudio { get; set; } = true;
    public bool Microphone { get; set; } = true;
    public string OutputFolder { get; set; } = DefaultOutputFolder();

    // --- UI / Desktop / Parity settings ---
    public string ThemePreference { get; set; } = "System"; // System, Dark, Light
    public bool FirstRunCompleted { get; set; }
    public bool StartWithWindows { get; set; } // Never registered by default
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public string PrimaryHotkey { get; set; } = "alt+s";
    public List<ExtraHotkeyBinding> ExtraHotkeys { get; set; } = [];
    public int CleanupDays { get; set; } // 0 = disabled
    public int CleanupGb { get; set; } // 0 = disabled
    public string LibrarySort { get; set; } = "newest"; // newest, oldest, largest, longest
    public bool ToastNotifications { get; set; } = true;
    public bool SaveSound { get; set; } = true;
    public bool CheckUpdates { get; set; } = true; // Consumed by windows/Support updater

    [JsonIgnore]
    public double EstimatedBufferMegabytes =>
        Codec.Equals("av1", StringComparison.OrdinalIgnoreCase)
            ? BitrateMbps * 0.6 * Seconds / 8.0
            : BitrateMbps * Seconds / 8.0;

    [JsonIgnore]
    public string QualityPresetName => BitrateMbps switch
    {
        8 => "light",
        12 => "high",
        20 => "max",
        _ => "custom"
    };

    public static string DefaultOutputFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clips");

    public Flick.RecorderSettings ToRecorderSettings() => new()
    {
        MonitorIndex = MonitorIndex,
        GameWindow = GameWindow,
        MaxHeight = MaxHeight,
        Codec = string.IsNullOrWhiteSpace(Codec) ? "auto" : Codec,
        MicDevice = MicDevice ?? "",
        PerAppAudio = PerAppAudio,
        TrackGame = TrackGame,
        TrackVoice = TrackVoice,
        TrackOther = TrackOther,
        PauseWithoutGame = PauseWithoutGame,
        TestSource = TestSource,
        FileTemplate = FormatHelper.ValidateTemplate(FileTemplate) is null
            ? FileTemplate
            : FormatHelper.DefaultTemplate,
        Seconds = Math.Clamp(Seconds, 15, 600),
        Fps = Math.Clamp(Fps, 15, 240),
        BitrateMbps = Math.Clamp(BitrateMbps, 2, 80),
        Encoder = string.IsNullOrWhiteSpace(Encoder) ? "auto" : Encoder,
        SystemAudio = SystemAudio,
        Microphone = Microphone,
        OutputFolder = string.IsNullOrWhiteSpace(OutputFolder) ? DefaultOutputFolder() : OutputFolder
    };

    public void Normalize()
    {
        Seconds = Math.Clamp(Seconds, 15, 600);
        Fps = Math.Clamp(Fps, 15, 240);
        BitrateMbps = Math.Clamp(BitrateMbps, 2, 80);
        if (MaxHeight is not (0 or 720 or 1080 or 1440 or 2160))
            MaxHeight = Math.Max(0, MaxHeight);
        if (Codec is not ("auto" or "av1" or "h264"))
            Codec = "auto";
        if (Encoder is not ("auto" or "h264_amf" or "h264_nvenc" or "h264_qsv"))
            Encoder = "auto";
        if (ThemePreference is not ("System" or "Dark" or "Light"))
            ThemePreference = "System";
        if (LibrarySort is not ("newest" or "oldest" or "largest" or "longest"))
            LibrarySort = "newest";
        if (string.IsNullOrWhiteSpace(PrimaryHotkey))
            PrimaryHotkey = "alt+s";
        if (string.IsNullOrWhiteSpace(OutputFolder))
            OutputFolder = DefaultOutputFolder();
        if (FormatHelper.ValidateTemplate(FileTemplate) is not null)
            FileTemplate = FormatHelper.DefaultTemplate;
        CleanupDays = Math.Max(0, CleanupDays);
        CleanupGb = Math.Max(0, CleanupGb);
        ExtraHotkeys ??= [];
        ExtraHotkeys = ExtraHotkeys
            .Where(h => !string.IsNullOrWhiteSpace(h.Combo))
            .Take(3)
            .Select(h => new ExtraHotkeyBinding
            {
                Combo = h.Combo.Trim().ToLowerInvariant(),
                Seconds = Math.Clamp(h.Seconds, 15, 300)
            })
            .ToList();
    }

    public AppSettings Clone() => new()
    {
        MonitorIndex = MonitorIndex,
        GameWindow = GameWindow,
        MaxHeight = MaxHeight,
        Codec = Codec,
        MicDevice = MicDevice,
        PerAppAudio = PerAppAudio,
        TrackGame = TrackGame,
        TrackVoice = TrackVoice,
        TrackOther = TrackOther,
        PauseWithoutGame = PauseWithoutGame,
        TestSource = TestSource,
        FileTemplate = FileTemplate,
        Seconds = Seconds,
        Fps = Fps,
        BitrateMbps = BitrateMbps,
        Encoder = Encoder,
        SystemAudio = SystemAudio,
        Microphone = Microphone,
        OutputFolder = OutputFolder,
        ThemePreference = ThemePreference,
        FirstRunCompleted = FirstRunCompleted,
        StartWithWindows = StartWithWindows,
        MinimizeToTrayOnClose = MinimizeToTrayOnClose,
        PrimaryHotkey = PrimaryHotkey,
        ExtraHotkeys = ExtraHotkeys.Select(h => new ExtraHotkeyBinding { Combo = h.Combo, Seconds = h.Seconds }).ToList(),
        CleanupDays = CleanupDays,
        CleanupGb = CleanupGb,
        LibrarySort = LibrarySort,
        ToastNotifications = ToastNotifications,
        SaveSound = SaveSound,
        CheckUpdates = CheckUpdates
    };
}
