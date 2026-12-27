using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Flick.App.Views;

/// <summary>Plays a clip above a timeline of aligned lanes, with trimming, a per-track mix, export and sharing.</summary>
public sealed partial class PlayerPage : Page
{
    private const int WaveformBuckets = 480;
    private const int FilmstripFrames = 12;
    private const double RulerHeight = 20, VideoLaneHeight = 52, AudioLaneHeight = 36;
    private const double MinTrimSeconds = 1.0;

    private enum Drag { None, Scrub, TrimIn, TrimOut }

    private App? _app;
    private string _clipPath = "";
    private List<ClipItem> _playlist = [];
    private MediaPlayer? _player;
    private MultiTrackAudioPlayer? _audioMixer;
    private readonly DispatcherTimer _positionTimer;
    private readonly List<AudioTrackInfo> _audioTracks = [];
    private readonly Dictionary<int, ShapePath> _waves = [];
    private Grid? _filmstrip;
    private List<double> _keyframes = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _exportCts;
    private double _duration, _trimIn, _trimOut;
    private double? _scrub;
    private Drag _drag;
    private bool _isMuted;
    private double _volume = 1.0;
    private bool _fullscreen;
    private bool _dialogOpen;

    public PlayerPage()
    {
        try { InitializeComponent(); }
        catch (Exception ex) { App.LogFailure(ex); throw; }

        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _positionTimer.Tick += PositionTimer_Tick;
        Loaded += (_, _) => Focus(FocusState.Programmatic); // for the keyboard shortcuts
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not PlayerNavigationArgs args) return;
        _app = args.App;
        _playlist = args.Playlist?.ToList() ?? [];
        LoadClip(args.ClipPath);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _ = ReleaseMedia();
        _app?.MainWindow?.LeavePlayer();
    }

    public void SuspendTimeline()
    {
        _positionTimer.Stop();
        _player?.Pause();
        _audioMixer?.Pause();
    }

    public void ResumeTimeline()
    {
        if (_player is not null) _positionTimer.Start();
    }

    /// <summary>Stops playback at once. The task ends when the clip's file is closed, which can take a second.</summary>
    public Task ReleaseMedia()
    {
        _positionTimer.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _exportCts?.Cancel();
        var (mixer, player) = (_audioMixer, _player);
        (_audioMixer, _player) = (null, null);
        try
        {
            mixer?.Pause();
            player?.Pause();
            if (player is not null) VideoElement.SetMediaPlayer(null);
        }
        catch { }
        // Off the window's thread, so going back or on to the next clip doesn't wait for it.
        return Task.Run(() =>
        {
            try { mixer?.Dispose(); } catch { }
            try
            {
                if (player is null) return;
                player.Source = null;
                player.Dispose();
            }
            catch { }
        });
    }

    private void LoadClip(string path)
    {
        _ = ReleaseMedia();
        _clipPath = path;
        _duration = _trimIn = _trimOut = 0;
        _scrub = null;
        _drag = Drag.None;
        _keyframes = [];
        _audioTracks.Clear();
        PlaybackErrorText.Visibility = Visibility.Collapsed;
        ExportStatus.Text = "";
        BuildLanes();
        UpdateTrimText();

        var (gameKey, title, _) = FormatHelper.ParseClipStem(Path.GetFileNameWithoutExtension(path));
        _app?.MainWindow?.EnterPlayer(title, gameKey);
        _app?.MainWindow?.SetPlayerDetails("");
        if (_app is not null)
            ShowFavorite(ClipLibraryService.LoadFavorites(_app.Settings.OutputFolder).Contains(Path.GetFileName(path)));
        int index = PlaylistIndex();
        PrevClipButton.IsEnabled = index > 0;
        NextClipButton.IsEnabled = index >= 0 && index < _playlist.Count - 1;

        try
        {
            var player = new MediaPlayer { AutoPlay = true, Volume = _volume, IsMuted = _isMuted };
            // Events of a clip that has been left are ignored.
            void OnUi(Action action) => _app?.UiDispatcher?.TryEnqueue(() => { if (_player == player) action(); });
            player.MediaOpened += (_, _) => OnUi(() => SetDuration(player.PlaybackSession.NaturalDuration.TotalSeconds));
            player.MediaFailed += (_, args) => OnUi(() => ShowPlaybackError($"This clip can't be played. {args.ErrorMessage}"));
            player.MediaEnded += (_, _) => OnUi(OnEnded);
            player.PlaybackSession.PlaybackStateChanged += (_, _) => OnUi(OnPlaybackStateChanged);
            _player = player;
            player.Source = MediaSource.CreateFromUri(new Uri(path));
            VideoElement.SetMediaPlayer(player);
            _positionTimer.Start();
        }
        catch (Exception ex) { ShowPlaybackError($"This clip can't be played. {ex.Message}"); }

        _loadCts = new CancellationTokenSource();
        _ = LoadTimelineAsync(path, _loadCts.Token);
    }

    private void ShowPlaybackError(string message)
    {
        PlaybackErrorText.Text = message;
        PlaybackErrorText.Visibility = Visibility.Visible;
    }

    private void SetDuration(double seconds)
    {
        if (seconds <= 0 || _duration > 0) return;
        _duration = seconds;
        _trimIn = 0;
        _trimOut = seconds;
        UpdateTrim();
    }

    // --- Loading ---
    private async Task LoadTimelineAsync(string path, CancellationToken ct)
    {
        if (_app is null) return;
        var media = _app.Ffmpeg;
        try
        {
            // One reader at a time: on a hard disk, several would fight each other and the playing video.
            // The first pass also leaves the file in the system's cache for the next ones.
            var info = await Task.Run(() => media.ProbeClipAsync(path, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (info is null) return;

            SetDuration(info.DurationSeconds);
            _audioTracks.AddRange(info.AudioTracks);
            BuildLanes();
            var file = new FileInfo(path);
            _app.MainWindow?.SetPlayerDetails(string.Join(" · ", new[]
            {
                info.Height > 0 ? $"{info.Height}p{(info.Fps >= 1 ? $" {Math.Round(info.Fps)}" : "")}" : "",
                info.VideoCodec.ToUpperInvariant(),
                FormatHelper.FormatBytes(file.Length),
                FormatHelper.FormatWhen(file.LastWriteTime)
            }.Where(part => part.Length > 0)));

            await LoadAudioAsync(path, ct);
            _keyframes = await Task.Run(() => media.GetKeyframesAsync(path, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (_trimIn > 0) SetTrimIn(_trimIn); // trimmed before the keyframes were known
            await LoadFilmstripAsync(path, info.DurationSeconds, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.LogFailure(ex); }
    }

    private async Task LoadFilmstripAsync(string path, double duration, CancellationToken ct)
    {
        bool fromKeyframes = _keyframes.Count >= FilmstripFrames;
        var strip = await Task.Run(() => _app!.Ffmpeg.GenerateFilmstripAsync(path, duration, FilmstripFrames, fromKeyframes, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (strip is null || _filmstrip is null) return;
        // One tile per frame, so each is cropped rather than stretched as the window widens.
        using var stream = await (await StorageFile.GetFileFromPathAsync(strip)).OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint width = decoder.PixelWidth / FilmstripFrames;
        for (int i = 0; i < FilmstripFrames; i++)
        {
            var frame = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { Bounds = new BitmapBounds { X = (uint)i * width, Width = width, Height = decoder.PixelHeight } },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(frame);
            ct.ThrowIfCancellationRequested();
            var tile = new Grid(); // a Grid clips an image larger than its cell
            tile.Children.Add(new Image { Source = source, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            tile.SizeChanged += (_, e) => tile.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            Grid.SetColumn(tile, i);
            _filmstrip.Children.Add(tile);
        }
    }

    private async Task LoadAudioAsync(string path, CancellationToken ct)
    {
        var media = _app!.Ffmpeg;
        var inputs = new List<(int AudioIndex, string WavPath)>();
        var tracks = _audioTracks.ToList();
        var wavs = await Task.Run(() => media.ExtractAudioTracksAsync(path, tracks.Select(track => track.AudioIndex).ToList(), ct), ct);
        ct.ThrowIfCancellationRequested();
        for (int i = 0; i < tracks.Count; i++)
        {
            if (wavs[i] is not { } wav) continue;
            inputs.Add((tracks[i].AudioIndex, wav));
            tracks[i].WaveformPeaks = await Task.Run(() => FfmpegService.ReadWaveformPeaks(wav, WaveformBuckets), ct);
            ct.ThrowIfCancellationRequested();
            DrawWave(tracks[i]);
        }
        if (inputs.Count == 0) return;

        var mixer = new MultiTrackAudioPlayer();
        mixer.SetMasterVolume(_volume, _isMuted);
        foreach (var track in _audioTracks) mixer.SetTrackMix(track.AudioIndex, track.VolumePercent, track.IsMuted);
        bool ready = await mixer.InitializeAsync(inputs, ct);
        if (!ready || ct.IsCancellationRequested || _player is null)
        {
            mixer.Dispose();
            return;
        }
        // The mixer plays every track on one clock; the video player only knows one track at a time.
        foreach (var track in _audioTracks) mixer.SetTrackMix(track.AudioIndex, track.VolumePercent, track.IsMuted);
        mixer.SetMasterVolume(_volume, _isMuted);
        _audioMixer = mixer;
        _player.IsMuted = true;
        mixer.Seek(_player.PlaybackSession.Position);
        if (IsPlaying) mixer.Play();
    }

    // --- Lanes ---
    private static Style AppStyle(string key) => (Style)Application.Current.Resources[key];

    private void BuildLanes()
    {
        LaneLabels.Children.Clear();
        LaneStack.Children.Clear();
        _waves.Clear();

        LaneLabels.Children.Add(new Border { Height = RulerHeight });
        LaneStack.Children.Add(Lane(RulerHeight));

        LaneLabels.Children.Add(new Border { Height = VideoLaneHeight, Child = LaneName("Video") });
        _filmstrip = Lane(VideoLaneHeight);
        for (int i = 0; i < FilmstripFrames; i++) _filmstrip.ColumnDefinitions.Add(new ColumnDefinition());
        LaneStack.Children.Add(_filmstrip);

        foreach (var track in _audioTracks) AddAudioLane(track);
    }

    private static Grid Lane(double height) => new() { Height = height, Style = AppStyle("FlickLaneStyle") };

    private static TextBlock LaneName(string text) => new()
    {
        Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void AddAudioLane(AudioTrackInfo track)
    {
        var lane = Lane(AudioLaneHeight);
        var wave = new ShapePath { Style = AppStyle("FlickWaveStyle"), RenderTransformOrigin = new Point(0.5, 0.5) };
        lane.Children.Add(wave);
        lane.SizeChanged += (_, _) => DrawWave(track);
        _waves[track.AudioIndex] = wave;
        LaneStack.Children.Add(lane);

        var row = new Grid { Height = AudioLaneHeight, ColumnSpacing = 4 };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(64), new GridLength(36) })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        void Put(FrameworkElement element, int column)
        {
            Grid.SetColumn(element, column);
            row.Children.Add(element);
        }

        var name = LaneName(track.Title);
        ToolTipService.SetToolTip(name, $"{track.Title} · {track.DetailLabel}");
        Put(name, 0);
        var icon = new FontIcon { FontSize = 13 };
        var mute = new Button { Style = AppStyle("FlickIconButtonStyle"), Width = 28, Height = 28, Content = icon };
        Put(mute, 1);
        var slider = new Slider { Maximum = 200, Value = track.VolumePercent, VerticalAlignment = VerticalAlignment.Center, AllowFocusOnInteraction = false };
        ToolTipService.SetToolTip(slider, "Track volume, 0 to 200%");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, $"{track.Title} volume");
        Put(slider, 2);
        var percent = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Style = AppStyle("FlickMutedTextStyle") };
        Put(percent, 3);
        LaneLabels.Children.Add(row);

        void Apply()
        {
            icon.Glyph = track.IsMuted ? "\uE74F" : "\uE767";
            var action = $"{(track.IsMuted ? "Unmute" : "Mute")} {track.Title}";
            ToolTipService.SetToolTip(mute, action);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(mute, action);
            percent.Text = track.VolumeLabel;
            lane.Opacity = track.IsMuted ? 0.4 : 1;
            wave.RenderTransform = new ScaleTransform { ScaleY = track.VolumePercent / 100 };
            _audioMixer?.SetTrackMix(track.AudioIndex, track.VolumePercent, track.IsMuted);
        }
        mute.Click += (_, _) => { track.IsMuted = !track.IsMuted; Apply(); };
        slider.ValueChanged += (_, e) =>
        {
            // 100% is easy to hit again, like on the Linux slider.
            track.VolumePercent = Math.Abs(e.NewValue - 100) < 5 ? 100 : e.NewValue;
            Apply();
        };
        Apply();
    }

    /// <summary>The peaks mirrored around the lane's centre.</summary>
    private void DrawWave(AudioTrackInfo track)
    {
        if (!_waves.TryGetValue(track.AudioIndex, out var wave) || wave.Parent is not Grid lane || track.WaveformPeaks.Length == 0) return;
        double width = lane.ActualWidth, mid = lane.ActualHeight / 2;
        if (width < 4) return;
        var peaks = track.WaveformPeaks;
        double step = width / (peaks.Length - 1);
        var points = new PointCollection();
        for (int i = 0; i < peaks.Length; i++) points.Add(new Point(i * step, mid - Math.Max(0.5, peaks[i] * (mid - 2))));
        for (int i = peaks.Length - 1; i >= 0; i--) points.Add(new Point(i * step, mid + Math.Max(0.5, peaks[i] * (mid - 2))));
        var figure = new PathFigure { StartPoint = points[0], IsClosed = true };
        figure.Segments.Add(new PolyLineSegment { Points = points });
        var shape = new PathGeometry();
        shape.Figures.Add(figure);
        wave.Width = width;
        wave.Height = lane.ActualHeight;
        wave.Data = shape;
    }

    private void Lanes_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverlay();

    private void UpdateOverlay()
    {
        double width = Lanes.ActualWidth, height = Lanes.ActualHeight;
        if (width < 4 || height < RulerHeight) return;
        double At(double seconds) => _duration > 0 ? Math.Clamp(seconds / _duration, 0, 1) * width : 0;
        double left = At(_trimIn), right = _duration > 0 ? At(_trimOut) : width;

        DimLeft.Width = left;
        DimLeft.Height = DimRight.Height = Math.Max(0, height - RulerHeight - 4);
        DimRight.Width = width - right;
        Canvas.SetLeft(DimRight, right);
        RangeFill.Width = Math.Max(0, right - left);
        Canvas.SetLeft(RangeFill, left);
        Canvas.SetLeft(HandleIn, Math.Clamp(left - 5, 0, width - 10));
        Canvas.SetLeft(HandleOut, Math.Clamp(right - 5, 0, width - 10));
        MovePlayhead();
    }

    private void MovePlayhead()
    {
        double position = Position;
        double ratio = _duration > 0 ? Math.Clamp(position / _duration, 0, 1) : 0;
        Playhead.Height = Lanes.ActualHeight;
        Canvas.SetLeft(Playhead, Math.Clamp(ratio * Lanes.ActualWidth - 1, 0, Math.Max(0, Lanes.ActualWidth - 2)));
        if (_fullscreen) FullscreenFill.Width = ratio * FullscreenSeek.ActualWidth;
        var time = $"{FormatHelper.FormatDuration(Math.Round(position))} / {FormatHelper.FormatDuration(Math.Round(_duration))}";
        if (TimeText.Text != time) TimeText.Text = time;
    }

    /// <summary>On the ruler, near a handle drags it; anywhere else seeks.</summary>
    private Drag HitTest(FrameworkElement surface, Point point)
    {
        if (surface != Lanes || point.Y > RulerHeight || _duration <= 0) return Drag.Scrub;
        double toIn = Math.Abs(point.X - _trimIn / _duration * surface.ActualWidth);
        double toOut = Math.Abs(point.X - _trimOut / _duration * surface.ActualWidth);
        return Math.Min(toIn, toOut) > 10 ? Drag.Scrub : toIn <= toOut ? Drag.TrimIn : Drag.TrimOut;
    }

    private void Lanes_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var surface = (Controls.LaneSurface)sender;
        var point = e.GetCurrentPoint(surface);
        if (_duration <= 0 || !point.Properties.IsLeftButtonPressed) return;
        _drag = HitTest(surface, point.Position);
        surface.CapturePointer(e.Pointer);
        if (_drag == Drag.Scrub) DragTo(surface, point.Position.X);
        e.Handled = true;
    }

    private void Lanes_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var surface = (Controls.LaneSurface)sender;
        var point = e.GetCurrentPoint(surface).Position;
        if (_drag == Drag.None)
            surface.ShowCursor(HitTest(surface, point) == Drag.Scrub ? InputSystemCursorShape.Arrow : InputSystemCursorShape.SizeWestEast);
        else
            DragTo(surface, point.X);
    }

    private void Lanes_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _drag = Drag.None;
        _scrub = null;
        ((UIElement)sender).ReleasePointerCaptures();
    }

    private void DragTo(FrameworkElement surface, double x)
    {
        double seconds = Math.Clamp(x / Math.Max(1, surface.ActualWidth), 0, 1) * _duration;
        if (_drag == Drag.TrimIn) SetTrimIn(seconds);
        else if (_drag == Drag.TrimOut) SetTrimOut(seconds);
        else
        {
            _scrub = seconds;
            SeekTo(seconds);
        }
    }

    // --- Trim ---
    // An export copies the video untouched, so it can only start on a keyframe: the handle lands on one.
    private void SetTrimIn(double seconds)
    {
        if (_duration <= 0) return;
        double latest = _trimOut - MinTrimSeconds;
        if (latest < 0) return;
        double start = FfmpegService.SnapStartToKeyframe(_keyframes, Math.Clamp(seconds, 0, latest));
        if (_keyframes.Count == 0 || start > latest) start = Math.Clamp(seconds, 0, latest);
        _trimIn = start;
        UpdateTrim();
    }

    private void SetTrimOut(double seconds)
    {
        if (_duration <= 0 || _trimIn + MinTrimSeconds > _duration) return;
        _trimOut = Math.Clamp(seconds, _trimIn + MinTrimSeconds, _duration);
        UpdateTrim();
    }

    private bool IsTrimmed => _trimIn > 0.05 || _trimOut < _duration - 0.05;

    private void UpdateTrim()
    {
        UpdateTrimText();
        UpdateOverlay();
    }

    private void UpdateTrimText()
    {
        TrimText.Text = $"{FormatHelper.FormatDuration(Math.Round(_trimIn))} – {FormatHelper.FormatDuration(Math.Round(_trimOut))} · {Math.Round(_trimOut - _trimIn)}s";
        ResetTrimButton.IsEnabled = _duration > 0 && IsTrimmed; // always in place, so Export never moves under the pointer
        ExportButton.IsEnabled = ShareButton.IsEnabled = _duration > 0 && _exportCts is null;
    }

    private void ResetTrim_Click(object sender, RoutedEventArgs e)
    {
        _trimIn = 0;
        _trimOut = _duration;
        UpdateTrim();
    }

    // --- Playback ---
    private bool IsPlaying => _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
    private double Position => _scrub ?? _player?.PlaybackSession.Position.TotalSeconds ?? 0;

    private void PositionTimer_Tick(object? sender, object e)
    {
        if (_player is null) return;
        if (IsPlaying && _scrub is null)
        {
            if (IsTrimmed && Position >= _trimOut) SeekTo(_trimIn); // the selected range loops
            else _audioMixer?.SyncToVideoClock(_player.PlaybackSession.Position, maxDriftMs: 80.0);
        }
        MovePlayhead();
    }

    private void OnEnded()
    {
        if (_player is null || !IsTrimmed) return;
        SeekTo(_trimIn);
        _player.Play();
    }

    private void OnPlaybackStateChanged()
    {
        PlayPauseIcon.Glyph = IsPlaying ? "\uE769" : "\uE768";
        if (_player is null || _audioMixer is null) return;
        if (IsPlaying)
        {
            _audioMixer.Seek(_player.PlaybackSession.Position);
            _audioMixer.Play();
        }
        else _audioMixer.Pause();
    }

    private void TogglePlayPause()
    {
        if (_player is null) return;
        if (IsPlaying)
        {
            _player.Pause();
            return;
        }
        if (_duration > 0 && Position >= _duration - 0.1) SeekTo(_trimIn);
        _player.Play();
    }

    private void SeekTo(double seconds)
    {
        if (_player is null || _duration <= 0) return;
        var target = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, _duration));
        _player.PlaybackSession.Position = target;
        _audioMixer?.Seek(target);
        MovePlayhead();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void Video_Tapped(object sender, TappedRoutedEventArgs e) => TogglePlayPause();

    private void Video_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        TogglePlayPause(); // undo the first tap
        ToggleFullscreen();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        ApplyVolume();
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        _volume = Math.Clamp(e.NewValue / 100.0, 0, 1);
        _isMuted = _volume <= 0.001;
        if (VolumeIcon is not null) ApplyVolume();
    }

    private void ApplyVolume()
    {
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        _audioMixer?.SetMasterVolume(_volume, _isMuted);
        if (_player is null) return;
        _player.IsMuted = _isMuted || _audioMixer is not null;
        _player.Volume = _volume;
    }

    // --- Clip actions ---
    private int PlaylistIndex() => _playlist.FindIndex(c => c.FilePath.Equals(_clipPath, StringComparison.OrdinalIgnoreCase));

    private void Step(int by)
    {
        int index = PlaylistIndex();
        if (index >= 0 && index + by >= 0 && index + by < _playlist.Count) LoadClip(_playlist[index + by].FilePath);
    }

    private void PrevClip_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void NextClip_Click(object sender, RoutedEventArgs e) => Step(1);

    private void ShowFavorite(bool on) => FavoriteFill.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_app is not null)
            ShowFavorite(ClipLibraryService.ToggleFavorite(_app.Settings.OutputFolder, Path.GetFileName(_clipPath)));
    }

    private void RevealButton_Click(object sender, RoutedEventArgs e) => ClipLibraryService.RevealInExplorer(_clipPath);

    private void ExternalPlayerButton_Click(object sender, RoutedEventArgs e)
    {
        _player?.Pause();
        ClipLibraryService.OpenExternalPlayer(_clipPath);
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e) => await DeleteAsync();

    private async Task DeleteAsync()
    {
        if (_app is null || _dialogOpen) return;
        var path = _clipPath;
        var result = await ShowDialogAsync(new ContentDialog
        {
            Title = "Delete this clip?",
            Content = new TextBlock { Text = $"{Path.GetFileName(path)}\n\nIt moves to the Recycle Bin. You can undo right after.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        });
        if (result != ContentDialogResult.Primary) return;
        await ReleaseMedia(); // the file can only be moved once it's closed
        _app.MainWindow?.StageTrashWithUndo([path]);
        _app.MainWindow?.BackToClips();
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = XamlRoot;
        dialog.RequestedTheme = ActualTheme;
        _dialogOpen = true;
        try { return await dialog.ShowAsync(); }
        finally
        {
            _dialogOpen = false;
            Focus(FocusState.Programmatic);
        }
    }

    // --- Export and share ---
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || _exportCts is not null || _duration <= 0) return;
        var source = _clipPath;
        var output = Path.Combine(Path.GetDirectoryName(source)!, $"{Path.GetFileNameWithoutExtension(source)}_trim.mp4");
        using var cts = _exportCts = new CancellationTokenSource();
        ExportStatus.Text = "Exporting…";
        UpdateTrimText();
        var status = "";
        try
        {
            var tracks = _audioTracks.ToList();
            var (start, end) = (_trimIn, _trimOut);
            var saved = await Task.Run(() => _app.Ffmpeg.ExportTrimAsync(source, output, start, end, true, tracks, null, cts.Token));
            status = "Exported";
            _app.MainWindow?.ShowNotification($"Exported {Path.GetFileName(saved)}", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _app.MainWindow?.ShowNotification($"Export failed. {ex.Message}", InfoBarSeverity.Error); }
        _exportCts = null;
        if (_clipPath == source) ExportStatus.Text = status;
        UpdateTrimText();
    }

    private async void Share_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || _dialogOpen || _duration <= 0) return;
        _player?.Pause();
        await ShowDialogAsync(new ShareDialog(_app, _clipPath, _trimIn, _trimOut, [.. _audioTracks]));
    }

    // --- Fullscreen and keyboard ---
    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_app?.MainWindow is null) return;
        _fullscreen = _app.MainWindow.TryToggleFullscreen();
        var editing = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        Timeline.Visibility = EditTools.Visibility = FileTools.Visibility = PrevClipButton.Visibility = NextClipButton.Visibility = editing;
        FullscreenSeek.Visibility = _fullscreen ? Visibility.Visible : Visibility.Collapsed;
        FullscreenIcon.Glyph = _fullscreen ? "\uE73F" : "\uE740";
        Focus(FocusState.Programmatic);
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen) return;
        bool handled = true;
        switch (e.Key)
        {
            case VirtualKey.Space or VirtualKey.K when !e.KeyStatus.WasKeyDown: TogglePlayPause(); break;
            case VirtualKey.Left: SeekTo(Position - 5); break;
            case VirtualKey.Right: SeekTo(Position + 5); break;
            case VirtualKey.Up: VolumeSlider.Value += 10; break;
            case VirtualKey.Down: VolumeSlider.Value -= 10; break;
            case VirtualKey.M: MuteButton_Click(this, e); break;
            case VirtualKey.I: SetTrimIn(Position); break;
            case VirtualKey.O: SetTrimOut(Position); break;
            case VirtualKey.F when !e.KeyStatus.WasKeyDown: ToggleFullscreen(); break;
            case VirtualKey.PageUp: Step(-1); break;
            case VirtualKey.PageDown: Step(1); break;
            case VirtualKey.Delete: _ = DeleteAsync(); break;
            case VirtualKey.Escape when _fullscreen: ToggleFullscreen(); break;
            case VirtualKey.Escape: _app?.MainWindow?.BackToClips(); break;
            default: handled = false; break;
        }
        e.Handled = handled;
    }
}
