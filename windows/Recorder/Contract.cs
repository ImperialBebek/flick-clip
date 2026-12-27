namespace Flick;

public sealed record RecorderSettings
{
    public int MonitorIndex { get; init; } = -1; // -1 follows the game
    public int MaxHeight { get; init; } = 1080; // 0 for native
    public string Codec { get; init; } = "auto"; // auto, av1, h264
    public string MicDevice { get; init; } = ""; // endpoint ID or default
    public bool PerAppAudio { get; init; }
    public bool TrackGame { get; init; } = true;
    public bool TrackVoice { get; init; } = true;
    public bool TrackOther { get; init; }
    public bool PauseWithoutGame { get; init; }
    /// <summary>Record only the game's window: idle without a game, never the screen.</summary>
    public bool GameWindow { get; init; }
    public bool TestSource { get; init; }
    public string FileTemplate { get; init; } = "{game}_{date}_{time}";
    public int Seconds { get; init; } = 60;
    public int Fps { get; init; } = 60;
    public int BitrateMbps { get; init; } = 12;
    public string Encoder { get; init; } = "auto"; // auto, h264_amf, h264_nvenc, h264_qsv
    public bool SystemAudio { get; init; } = true;
    public bool Microphone { get; init; } = true;
    public string OutputFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clips");
}

public interface IRecorder : IAsyncDisposable
{
    bool IsRunning { get; }
    double BufferedSeconds { get; }
    string Status { get; }
    Task StartAsync(RecorderSettings settings);
    Task StopAsync();
    Task<string> SaveAsync(int? lastSeconds = null);
}

