using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;

namespace Flick.App.Views;

public sealed partial class MainWindow : Window
{
    private readonly App _app;
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _undoTimer;
    private List<PendingTrashItem>? _activeUndoBatch;
    private bool _isHiddenToTray;
    private bool _firstRunPromptShown;
    private readonly GameIconService _gameIcons = new();
    private readonly Dictionary<string, SidebarEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly IconSource _appIcon = new ImageIconSource
    {
        ImageSource = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "flick.ico"))) { DecodePixelWidth = 32 }
    };
    private string _groupKey = ClipLibraryService.AllClipsKey;
    private string? _pillGame;
    private bool _playerOpen;

    /// <summary>Icons for more games were found; see <see cref="GameIcon"/>.</summary>
    public event Action? GameIconsChanged;

    public ImageSource? GameIcon(string gameKey) => _icons.GetValueOrDefault(gameKey);

    private sealed record SidebarEntry(NavigationViewItem Item, TextBlock Label, TextBlock Count);

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        _appWindow.Resize(new SizeInt32(1180, 760));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "flick.ico");
        if (File.Exists(iconPath))
            _appWindow.SetIcon(iconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppTitleBar.IconSource = _appIcon;
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            double scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            presenter.PreferredMinimumWidth = (int)(900 * scale);
            presenter.PreferredMinimumHeight = (int)(600 * scale);
        }

        RootGrid.ActualThemeChanged += (_, _) => { ApplyTheme(); RefreshStatusUi(); };
        ApplyTheme();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            StatusInfoBar.IsOpen = false;
        };

        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _undoTimer.Tick += (_, _) => CommitPendingUndo();

        NavigateTo("clips");
        RefreshStatusUi();
        RefreshHotkeyWarning();
    }

    public void ApplyTheme()
    {
        ThemeHelper.ApplyTheme(RootGrid, _appWindow, _app.Settings.ThemePreference);
    }

    public void ShowFromTray()
    {
        bool restoring = _isHiddenToTray;
        _isHiddenToTray = false;
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOW);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetForegroundWindow(_hwnd);
        Activate();
        if (restoring)
        {
            if (ContentFrame.Content is PlayerPage player) player.ResumeTimeline();
            else RefreshLibrary();
        }
        RefreshStatusUi();

        if (!_app.Settings.FirstRunCompleted && !_firstRunPromptShown)
        {
            _firstRunPromptShown = true;
            if (RootGrid.IsLoaded) _ = ShowFirstRunDialogAsync();
            else RootGrid.Loaded += OnFirstLoad;
        }
    }

    private async void OnFirstLoad(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnFirstLoad;
        await ShowFirstRunDialogAsync();
    }

    public void HideToTray()
    {
        _isHiddenToTray = true;

        // Keep the user's edit range and any explicit export alive.
        if (ContentFrame.Content is PlayerPage player)
            player.SuspendTimeline();
        else if (ContentFrame.Content is ClipsPage clips)
            clips.CancelBackgroundWork();

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
    }

    public void ReleaseAllResources()
    {
        _toastTimer.Stop();
        _undoTimer.Stop();
        CommitPendingUndo();

        if (ContentFrame.Content is PlayerPage player)
            _ = player.ReleaseMedia();
        else if (ContentFrame.Content is ClipsPage clips)
            clips.CancelBackgroundWork();
    }

    public void NavigateTo(string tag)
    {
        if (tag == "settings")
        {
            NavView.SelectedItem = NavView.SettingsItem;
            if (ContentFrame.Content is not SettingsPage)
                ContentFrame.Navigate(typeof(SettingsPage), _app);
            return;
        }
        if (ContentFrame.Content is ClipsPage clips)
            clips.ShowGroup(_groupKey);
        else
            ContentFrame.Navigate(typeof(ClipsPage), new ClipsNavigationArgs(_app, this, _groupKey));
        ContentFrame.BackStack.Clear();
        SelectCurrentGroup();
    }

    private void SelectCurrentGroup()
    {
        if (_entries.TryGetValue(_groupKey, out var entry)) NavView.SelectedItem = entry.Item;
    }

    /// <summary>
    /// Fills the sidebar with All clips, Favorites and one entry per game.
    /// Returns the selected group, which falls back to All clips once a game has no clips left.
    /// </summary>
    public string UpdateSidebar(IReadOnlyList<ClipItem> clips)
    {
        var groups = ClipLibraryService.BuildGameGroups(clips);
        var items = new List<object>();
        var added = new List<GameGroupItem>();
        foreach (var group in groups)
        {
            if (!group.IsSpecial && items.Count == 2)
                items.Add(NavView.MenuItems.OfType<NavigationViewItemHeader>().FirstOrDefault()
                    ?? new NavigationViewItemHeader { Content = "Games" });
            if (!_entries.TryGetValue(group.Key, out var entry))
            {
                _entries[group.Key] = entry = CreateEntry(group);
                if (!group.IsSpecial) added.Add(group);
            }
            entry.Label.Text = group.Label;
            entry.Count.Text = group.CountText;
            ToolTipService.SetToolTip(entry.Item, group.Label);
            AutomationProperties.SetName(entry.Item, $"{group.Label}, {group.Count} {(group.Count == 1 ? "clip" : "clips")}");
            items.Add(entry.Item);
        }

        if (!items.SequenceEqual(NavView.MenuItems))
        {
            NavView.MenuItems.Clear();
            foreach (var item in items) NavView.MenuItems.Add(item);
            foreach (var gone in _entries.Keys.Except(groups.Select(g => g.Key), StringComparer.OrdinalIgnoreCase).ToList())
                _entries.Remove(gone);
        }
        FolderText.Text = _app.Settings.OutputFolder;
        ToolTipService.SetToolTip(FolderText, _app.Settings.OutputFolder);
        UsageText.Text = $"{clips.Count} {(clips.Count == 1 ? "clip" : "clips")} · {FormatHelper.FormatBytes(clips.Sum(c => c.Bytes))}";
        if (!_entries.ContainsKey(_groupKey)) _groupKey = ClipLibraryService.AllClipsKey;
        if (ContentFrame.Content is not SettingsPage) SelectCurrentGroup();
        if (added.Count > 0) _ = LoadGameIconsAsync(added);
        return _groupKey;
    }

    private static SidebarEntry CreateEntry(GameGroupItem group)
    {
        var label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var count = new TextBlock { FontSize = 12, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center };
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(count, 1);
        content.Children.Add(label);
        content.Children.Add(count);
        var item = new NavigationViewItem
        {
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Icon = group.IsSpecial
                ? new FontIcon { Glyph = group.Glyph }
                : new FontIcon { Glyph = FormatHelper.Initial(group.Label), FontFamily = new FontFamily("Segoe UI Variable Text"), FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = 13 },
            Tag = group.Key
        };
        return new SidebarEntry(item, label, count);
    }

    private async Task LoadGameIconsAsync(List<GameGroupItem> groups)
    {
        var found = await Task.Run(() => groups
            .Select(g => (g.Key, Path: _gameIcons.FindIconPath(g.Key, g.Label)))
            .Where(x => !string.IsNullOrEmpty(x.Path)).ToList());
        foreach (var (key, path) in found)
        {
            var image = new BitmapImage(new Uri(path!)) { DecodePixelWidth = 40 };
            _icons[key] = image;
            if (_entries.TryGetValue(key, out var entry)) entry.Item.Icon = new ImageIcon { Source = image };
        }
        if (found.Count > 0) GameIconsChanged?.Invoke();
    }

    public void ToggleSidebar() => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    private void AppTitleBar_PaneToggleRequested(TitleBar sender, object args) => ToggleSidebar();
    private void AppTitleBar_BackRequested(TitleBar sender, object args) => BackToClips();
    private void NavView_PaneOpening(NavigationView sender, object args)
    {
        UsagePanel.Visibility = Visibility.Visible;
        NavView.Clip = null;
        PlaceContent(paneOpen: true);
    }

    private void NavView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        UsagePanel.Visibility = Visibility.Collapsed;
        PlaceContent(paneOpen: false);
    }

    // The sidebar keeps its full width while closed, because a floating pane shuts as soon as its
    // size changes. Clipping it lets clicks through to the content underneath.
    private void NavView_PaneClosed(NavigationView sender, object args)
    {
        if (!NavView.IsPaneOpen)
            NavView.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, NavView.CompactPaneLength, 10000) };
    }

    private void ShowSidebar(bool show)
    {
        NavView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PlaceContent(NavView.IsPaneOpen);
    }

    /// <summary>Lines the content up with the sidebar. In a narrow window the open pane floats over it instead.</summary>
    private void PlaceContent(bool paneOpen)
    {
        bool sidebar = NavView.Visibility == Visibility.Visible;
        bool beside = paneOpen && NavView.PaneDisplayMode == NavigationViewPaneDisplayMode.Left;
        ContentHost.Margin = new Thickness(!sidebar ? 0 : beside ? NavView.OpenPaneLength : NavView.CompactPaneLength, 0, 0, 0);
        ContentHost.BorderThickness = new Thickness(sidebar ? 1 : 0, 1, 0, 0);
        ContentHost.CornerRadius = new CornerRadius(sidebar ? 8 : 0, 0, 0, 0);
    }

    /// <summary>The player takes the whole window: no sidebar, and the title bar names the clip.</summary>
    public void EnterPlayer(string title, string gameKey)
    {
        _playerOpen = true;
        ShowSidebar(false);
        AppTitleBar.IsPaneToggleButtonVisible = false;
        AppTitleBar.IsBackButtonVisible = true;
        AppTitleBar.Title = title;
        AppTitleBar.IconSource = GameIcon(gameKey) is { } icon ? new ImageIconSource { ImageSource = icon } : _appIcon;
    }

    public void SetPlayerDetails(string details) => AppTitleBar.Subtitle = details;

    public void LeavePlayer()
    {
        ExitFullscreenIfNeeded();
        _playerOpen = false;
        ShowSidebar(true);
        AppTitleBar.IsPaneToggleButtonVisible = true;
        AppTitleBar.IsBackButtonVisible = false;
        AppTitleBar.Title = "Flick";
        AppTitleBar.Subtitle = "";
        AppTitleBar.IconSource = _appIcon;
    }

    public void OpenClip(string clipPath, IReadOnlyList<ClipItem>? playlist = null)
    {
        ContentFrame.Navigate(typeof(PlayerPage), new PlayerNavigationArgs(_app, clipPath, playlist));
    }

    public void BackToClips()
    {
        NavigateTo("clips");
    }

    public void ShowNotification(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (_isHiddenToTray) return;
        _toastTimer.Stop();
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = "";
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
        _toastTimer.Start();
    }

    public void StageTrashWithUndo(IEnumerable<string> paths, Action? onRestored = null)
    {
        // Flush any previous pending batch to Recycle Bin before starting a new undo window.
        CommitPendingUndo();

        var batch = _app.Library.StageForTrash(paths);
        if (batch.Count == 0)
            return;

        _activeUndoBatch = batch;
        _onUndoRestored = onRestored;

        UndoInfoBar.Title = batch.Count == 1
            ? $"Moved \"{batch[0].FileName}\" to Recycle Bin"
            : $"Moved {batch.Count} clips to Recycle Bin";
        UndoInfoBar.Message = "Click Undo within 6 seconds to restore immediately.";
        UndoInfoBar.IsOpen = true;
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    private Action? _onUndoRestored;

    private void UndoTrashButton_Click(object sender, RoutedEventArgs e)
    {
        _undoTimer.Stop();
        if (_activeUndoBatch is not null)
        {
            var batch = _activeUndoBatch;
            _activeUndoBatch = null;
            int restored = _app.Library.RestoreBatch(batch);
            UndoInfoBar.IsOpen = false;
            ShowNotification(restored == 1 ? "Clip restored." : $"Restored {restored} clips.", InfoBarSeverity.Success);
            _onUndoRestored?.Invoke();
            _onUndoRestored = null;
            if (ContentFrame.Content is ClipsPage clips)
                clips.RefreshClips();
        }
    }

    private void UndoInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton)
            CommitPendingUndo();
    }

    private void CommitPendingUndo()
    {
        _undoTimer.Stop();
        if (_activeUndoBatch is null)
            return;
        var batch = _activeUndoBatch;
        _activeUndoBatch = null;
        _onUndoRestored = null;
        UndoInfoBar.IsOpen = false;
        _app.Library.CommitBatchToRecycleBin(batch);
    }

    public void RefreshLibrary()
    {
        if (_isHiddenToTray) return;
        if (ContentFrame.Content is ClipsPage clips)
            clips.RefreshClips();
        else
            UpdateSidebar(_app.Library.ListClips(_app.Settings.OutputFolder, _app.Settings.LibrarySort).ToList());
    }

    public void RefreshStatusUi()
    {
        if (_isHiddenToTray) return;

        var state = _app.Recorder.State;
        var game = state == RecorderState.Recording ? _app.Recorder.CurrentGame : null;
        bool warn = state == RecorderState.Error;
        var look = state == RecorderState.Recording ? "Recording" : warn ? "Warning" : "Idle";
        StatusDot.Style = (Style)Application.Current.Resources["FlickStatusDot" + look];
        StatusPill.Style = (Style)Application.Current.Resources["FlickStatusPill" + look];
        StatusText.Text = game ?? _app.Recorder.StateLabel; // the red dot already says recording
        StatusDetail.Text = _app.Recorder.StateDetail;
        ToolTipService.SetToolTip(StatusPill, _app.Recorder.StateLabel);
        AutomationProperties.SetName(StatusPill, _app.Recorder.StateLabel);
        StatusSaveButton.IsEnabled = state == RecorderState.Recording;
        StatusPauseButton.Content = _app.Recorder.IsRunning ? "Pause" : "Resume";
        if (game != _pillGame) _ = LoadPillIconAsync(_pillGame = game);
    }

    private async Task LoadPillIconAsync(string? game)
    {
        StatusIconHost.Visibility = Visibility.Collapsed;
        if (game is null) return;
        var path = await Task.Run(() => _gameIcons.FindIconPath(FormatHelper.Slug(game), game));
        if (path is null || game != _pillGame) return;
        StatusIcon.Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 32 };
        StatusIconHost.Visibility = Visibility.Visible;
    }

    public void RefreshHotkeyWarning()
    {
        var failed = _app.Tray?.FailedHotkeys ?? [];
        HotkeyWarningBar.Message = failed.Count == 0 ? ""
            : $"{string.Join(", ", failed.Select(FormatHelper.FormatHotkeyDisplay))} is used by another app. Choose another hotkey in Settings.";
        HotkeyWarningBar.IsOpen = failed.Count > 0;
    }

    // Back to the page, so Esc and the other shortcuts go on working.
    private void StatusFlyout_Closed(object sender, object e) => (ContentFrame.Content as Control)?.Focus(FocusState.Programmatic);

    private async void StatusSaveButton_Click(object sender, RoutedEventArgs e)
    {
        StatusFlyout.Hide();
        await _app.SaveClipAsync();
    }

    private async void StatusPauseButton_Click(object sender, RoutedEventArgs e)
    {
        StatusFlyout.Hide();
        await _app.ToggleRecordingAsync();
    }

    // Invoked rather than SelectionChanged, so choosing the current group again leaves the player.
    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
            NavigateTo("settings");
        else if (args.InvokedItemContainer?.Tag is string key)
        {
            _groupKey = key;
            NavigateTo("clips");
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var mode = e.NewSize.Width < 1020 ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        if (NavView.PaneDisplayMode == mode) return;
        NavView.PaneDisplayMode = mode;
        PlaceContent(NavView.IsPaneOpen);
    }

    private async Task ShowFirstRunDialogAsync()
    {
        var hotkey = FormatHelper.FormatHotkeyDisplay(_app.Settings.PrimaryHotkey);
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "Welcome to Flick",
            Content = new TextBlock
            {
                Text = $"Start a game and Flick finds it by itself.\n\nPress {hotkey} to save the last {_app.Settings.Seconds} seconds, with your game and microphone on separate tracks. Nothing is written to disk until you do.\n\nClosing this window keeps Flick running in the tray.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420
            },
            CloseButtonText = "Got it",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();

        var updated = _app.Settings.Clone();
        updated.FirstRunCompleted = true;
        _app.SaveSettings(updated);
    }

    public bool TryToggleFullscreen()
    {
        bool enter = _appWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        _appWindow.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        AppTitleBar.Visibility = enter ? Visibility.Collapsed : Visibility.Visible;
        ShowSidebar(!enter && !_playerOpen);
        return enter;
    }

    public void ExitFullscreenIfNeeded()
    {
        if (_appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) TryToggleFullscreen();
    }
}

public sealed record ClipsNavigationArgs(App App, MainWindow Window, string GroupKey);

public sealed record PlayerNavigationArgs(App App, string ClipPath, IReadOnlyList<ClipItem>? Playlist);
