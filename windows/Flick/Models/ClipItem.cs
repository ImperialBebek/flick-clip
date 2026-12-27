using Flick.App.Helpers;
using Microsoft.UI.Xaml.Media;

namespace Flick.App.Models;

public sealed class ClipItem : ObservableObject
{
    private string _filePath = "";
    private string _fileName = "";
    private string _title = "";
    private string _gameKey = "clip";
    private bool _isExported;
    private bool _isFavorite;
    private bool _isSelected;
    private double? _durationSeconds;
    private long _bytes;
    private DateTimeOffset _modified;
    private ImageSource? _thumbnail;
    private string _codecBadge = "";
    private string _resolutionBadge = "";
    private int _audioTrackCount;
    private bool _isHovered;
    private ImageSource? _icon;

    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    public string FileName
    {
        get => _fileName;
        set => SetProperty(ref _fileName, value);
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string GameKey
    {
        get => _gameKey;
        set => SetProperty(ref _gameKey, value);
    }

    public bool IsExported
    {
        get => _isExported;
        set => SetProperty(ref _isExported, value);
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (SetProperty(ref _isFavorite, value)) OnPropertyChanged(nameof(ShowStar));
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public double? DurationSeconds
    {
        get => _durationSeconds;
        set
        {
            if (SetProperty(ref _durationSeconds, value))
                OnPropertyChanged(nameof(DurationText));
        }
    }

    public long Bytes
    {
        get => _bytes;
        set
        {
            if (SetProperty(ref _bytes, value))
                OnPropertyChanged(nameof(SizeText));
        }
    }

    public DateTimeOffset Modified
    {
        get => _modified;
        set
        {
            if (SetProperty(ref _modified, value))
                OnPropertyChanged(nameof(WhenText));
        }
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public string CodecBadge
    {
        get => _codecBadge;
        set => SetProperty(ref _codecBadge, value);
    }

    public string ResolutionBadge
    {
        get => _resolutionBadge;
        set => SetProperty(ref _resolutionBadge, value);
    }

    public int AudioTrackCount
    {
        get => _audioTrackCount;
        set => SetProperty(ref _audioTrackCount, value);
    }

    /// <summary>The pointer is over the card; reveals the favorite star.</summary>
    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (SetProperty(ref _isHovered, value)) OnPropertyChanged(nameof(ShowStar));
        }
    }

    public bool ShowStar => _isFavorite || _isHovered;

    /// <summary>The game's icon, or null to show <see cref="Initial"/> instead.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public string Initial => FormatHelper.Initial(_title);
    public string WhenText => FormatHelper.FormatWhen(Modified);
    public string DurationText => DurationSeconds.HasValue
        ? FormatHelper.FormatDuration(DurationSeconds.Value)
        : "--:--";

    public string SizeText => FormatHelper.FormatBytes(Bytes);

}

public sealed class AudioTrackInfo : ObservableObject
{
    private double _volumePercent = 100;
    private bool _isMuted;
    private double[] _waveformPeaks = [];

    public int StreamIndex { get; init; }
    public int AudioIndex { get; init; }
    public string Title { get; init; } = "Audio";
    public string Codec { get; init; } = "";
    public int Channels { get; init; }
    public int SampleRate { get; init; }

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            if (SetProperty(ref _volumePercent, Math.Clamp(value, 0, 200)))
                OnPropertyChanged(nameof(VolumeLabel));
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set => SetProperty(ref _isMuted, value);
    }

    public double[] WaveformPeaks
    {
        get => _waveformPeaks;
        set => SetProperty(ref _waveformPeaks, value);
    }

    public string VolumeLabel => $"{Math.Round(_volumePercent)}%";
    public string DetailLabel =>
        $"{(string.IsNullOrWhiteSpace(Codec) ? "audio" : Codec.ToUpperInvariant())} · {(Channels > 0 ? $"{Channels}ch" : "—")}";
}

public sealed class ClipMediaInfo
{
    public double DurationSeconds { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string VideoCodec { get; init; } = "";
    public double Fps { get; init; }
    public List<AudioTrackInfo> AudioTracks { get; init; } = [];
    public string ResolutionLabel => Height > 0 ? $"{Width}×{Height}" : "";
}

public sealed class GameGroupItem
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Glyph { get; init; } = "\uE7FC"; // Game icon
    public int Count { get; init; }
    public bool IsSpecial { get; init; }
    public string CountText => Count.ToString();
}

public sealed class SharePresetInfo
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public required string Suffix { get; init; }
    public required string Extension { get; init; }
    public int? DefaultTargetMb { get; init; }
    public int? MaxHeight { get; init; }
    public int QualityCapKbps { get; init; }
    public bool HasSizePicker { get; init; }
    public bool IsGif => Id == "gif";

    public static readonly IReadOnlyList<SharePresetInfo> All =
    [
        new() { Id = "discord", Label = "Discord", Description = "H.264 MP4 sized for Discord upload limits", Suffix = "_discord", Extension = "mp4", DefaultTargetMb = 20, QualityCapKbps = 12_000, HasSizePicker = true },
        new() { Id = "whatsapp", Label = "WhatsApp", Description = "H.264 MP4 under 16 MB (max 720p)", Suffix = "_whatsapp", Extension = "mp4", DefaultTargetMb = 16, MaxHeight = 720, QualityCapKbps = 12_000 },
        new() { Id = "telegram", Label = "Telegram", Description = "H.264 MP4 under 50 MB (max 1080p)", Suffix = "_telegram", Extension = "mp4", DefaultTargetMb = 50, MaxHeight = 1080, QualityCapKbps = 12_000 },
        new() { Id = "x", Label = "X", Description = "High-compatibility H.264 MP4 (1080p, up to 512 MB)", Suffix = "_x", Extension = "mp4", DefaultTargetMb = 512, MaxHeight = 1080, QualityCapKbps = 8_000 },
        new() { Id = "reddit", Label = "Reddit", Description = "H.264 MP4 for Reddit video (1080p, up to 100 MB)", Suffix = "_reddit", Extension = "mp4", DefaultTargetMb = 100, MaxHeight = 1080, QualityCapKbps = 8_000 },
        new() { Id = "youtube", Label = "YouTube", Description = "High-quality H.264 MP4 at native resolution", Suffix = "_youtube", Extension = "mp4", DefaultTargetMb = null, MaxHeight = null, QualityCapKbps = 20_000 },
        new() { Id = "gif", Label = "GIF", Description = "Animated GIF (480p, 15 fps via ffmpeg)", Suffix = "_gif", Extension = "gif", DefaultTargetMb = null, MaxHeight = 480, QualityCapKbps = 0 },
        new() { Id = "custom", Label = "Custom", Description = "H.264 MP4 sized to a custom MB target", Suffix = "_custom", Extension = "mp4", DefaultTargetMb = 25, MaxHeight = null, QualityCapKbps = 12_000, HasSizePicker = true },
    ];
}

public sealed record ShareExportPlan(
    SharePresetInfo Preset,
    int? TargetMb,
    double EstimatedMb,
    string ResolutionLabel,
    int VideoKbps,
    int AudioKbps,
    int? MaxHeight,
    int? MaxFps,
    string? Warning);

public sealed record ShareExportResult(string OutputPath, long Bytes, string Summary);

public sealed class MonitorInfo
{
    public int Index { get; init; }
    public string DeviceName { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int RefreshHz { get; init; }
    public bool IsPrimary { get; init; }

    public string DisplayLabel => Index < 0
        ? "Auto (follow game monitor)"
        : $"{FriendlyName}{(IsPrimary ? " · Primary" : "")} ({Width}×{Height}{(RefreshHz > 0 ? $" @ {RefreshHz} Hz" : "")})";

    public static MonitorInfo AutoOption { get; } = new()
    {
        Index = -1,
        DeviceName = "auto",
        FriendlyName = "Auto (follow game monitor)"
    };
}

public sealed class AudioDeviceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsDefault { get; init; }

    public string DisplayLabel => string.IsNullOrEmpty(Id)
        ? "System default"
        : (IsDefault ? $"{Name} (default)" : Name);

    public static AudioDeviceInfo DefaultOption { get; } = new()
    {
        Id = "",
        Name = "System default",
        IsDefault = true
    };
}

public sealed class PendingTrashItem
{
    public required string OriginalPath { get; init; }
    public required string StagedPath { get; init; }
    public required string FileName { get; init; }
}
