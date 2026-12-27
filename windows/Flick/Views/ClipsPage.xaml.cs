using System.Collections.ObjectModel;
using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;

namespace Flick.App.Views;

public sealed partial class ClipsPage : Page
{
    private App? _app;
    private List<ClipItem> _allClips = [];
    private readonly ObservableCollection<ClipItem> _visibleClips = [];
    private MainWindow? _window;
    private string _selectedGroupKey = ClipLibraryService.AllClipsKey;
    private bool _suppressSortEvent;
    private CancellationTokenSource? _workCts;
    private readonly Queue<ClipItem> _pendingCards = new();
    private bool _loadingCards;
    private bool _isBoxDragging;
    private Point _boxStart;
    private uint _boxPointerId;
    private bool _boxPressed;
    private string _filter = "all"; // all, favorites, exported

    public ClipsPage()
    {
        InitializeComponent();
        ClipsGrid.ItemsSource = _visibleClips;
        SizeChanged += (_, e) => Toolbar_Arrange(e.NewSize.Width);
        Loaded += (_, _) => Focus(FocusState.Programmatic); // for the keyboard shortcuts
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ClipsNavigationArgs args)
            (_app, _window, _selectedGroupKey) = args;
        if (_window is not null)
        {
            _window.GameIconsChanged -= ApplyGameIcons;
            _window.GameIconsChanged += ApplyGameIcons;
        }
        if (_app is not null)
        {
            _suppressSortEvent = true;
            SelectSortCombo(_app.Settings.LibrarySort);
            _suppressSortEvent = false;
            RunCleanupButton.Visibility = (_app.Settings.CleanupDays > 0 || _app.Settings.CleanupGb > 0)
                ? Visibility.Visible
                : Visibility.Collapsed;
            BuildHint();
        }
        RefreshClips();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CancelBackgroundWork();
        foreach (var clip in _allClips) clip.IsHovered = false;
    }

    public void CancelBackgroundWork()
    {
        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = null;
        _pendingCards.Clear();
    }

    public void RefreshClips()
    {
        if (_app is null) return;
        CancelBackgroundWork();
        _workCts = new CancellationTokenSource();
        var ct = _workCts.Token;

        // Keep the cards of unchanged files, so a new clip doesn't reload the rest.
        var known = _allClips.ToDictionary(c => c.FilePath, StringComparer.OrdinalIgnoreCase);
        _allClips = _app.Library.ListClips(_app.Settings.OutputFolder, _app.Settings.LibrarySort).Select(clip =>
        {
            if (!known.TryGetValue(clip.FilePath, out var old) || old.Bytes != clip.Bytes || old.Modified != clip.Modified) return clip;
            old.IsFavorite = clip.IsFavorite;
            return old;
        }).ToList();
        UpdateSidebar();
        ApplyGameIcons();
        ApplyFilterAndSort();
        QueueVisibleCards();

        if (_app.Settings.LibrarySort == "longest") _ = LoadDurationsAsync([.. _allClips], ct);
    }

    private void ApplyFilterAndSort()
    {
        if (_app is null) return;
        IEnumerable<ClipItem> query = _allClips;

        bool favorites = _selectedGroupKey == ClipLibraryService.FavoritesKey;
        FilterBar.Visibility = favorites ? Visibility.Collapsed : Visibility.Visible;
        if (favorites)
        {
            query = query.Where(c => c.IsFavorite);
            HeadingText.Text = "Favorites";
        }
        else if (_selectedGroupKey != ClipLibraryService.AllClipsKey)
        {
            query = query.Where(c => c.GameKey.Equals(_selectedGroupKey, StringComparison.OrdinalIgnoreCase));
            HeadingText.Text = query.FirstOrDefault()?.Title ?? "Clips";
        }
        else
        {
            HeadingText.Text = "All clips";
        }
        int scope = query.Count();
        bool filtered = !favorites && _filter != "all";
        if (filtered) query = query.Where(c => _filter == "exported" ? c.IsExported : c.IsFavorite);

        var search = SearchBox.Text?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(c =>
                c.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                c.FileName.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var sorted = ClipLibraryService.SortClips(query, _app.Settings.LibrarySort);
        // An unchanged list keeps its scroll position.
        if (!sorted.SequenceEqual(_visibleClips))
        {
            _visibleClips.Clear();
            foreach (var clip in sorted)
                _visibleClips.Add(clip);
        }
        filtered |= !string.IsNullOrEmpty(search);
        CountText.Text = filtered ? $"{sorted.Count} of {scope} clips" : scope == 1 ? "1 clip" : $"{scope} clips";

        EmptyState.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClipsGrid.Visibility = sorted.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (sorted.Count == 0)
        {
            EmptyTitle.Text = filtered ? "No clips match this filter" : favorites ? "No favorites yet" : "No clips yet";
            EmptySubtitle.Text = filtered ? ""
                : favorites ? "Point at a clip and select its star to keep it here."
                : $"Play something, then press {FormatHelper.FormatHotkeyDisplay(_app.Settings.PrimaryHotkey)} to keep the last {_app.Settings.Seconds} seconds.";
            EmptySubtitle.Visibility = filtered ? Visibility.Collapsed : Visibility.Visible;
            ShowAllButton.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSelectionUi();
    }

    // Only cards on screen are probed and get a thumbnail: libraries can hold
    // thousands of clips, and a game may be running.
    private void ClipsGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not ClipItem clip) return;
        if (args.InRecycleQueue) clip.IsHovered = false;
        else QueueCard(clip);
    }

    private void QueueCard(ClipItem clip)
    {
        if (clip.Thumbnail is not null) return;
        _pendingCards.Enqueue(clip);
        if (!_loadingCards) _ = LoadCardsAsync();
    }

    /// <summary>Picks up cards whose loading was cut short by a refresh or by leaving the page.</summary>
    private void QueueVisibleCards()
    {
        if (ClipsGrid.ItemsPanelRoot is not ItemsWrapGrid { FirstCacheIndex: >= 0 } panel) return;
        for (int i = panel.FirstCacheIndex; i <= panel.LastCacheIndex && i < _visibleClips.Count; i++)
            QueueCard(_visibleClips[i]);
    }

    private void ApplyGameIcons()
    {
        if (_window is null) return;
        foreach (var clip in _allClips) clip.Icon = _window.GameIcon(clip.GameKey);
    }

    // Cards stretch to fill the row, 260 px at least, with a 16:9 thumbnail and a 34 px caption.
    private void ClipsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double gap = 16, minCard = 260, caption = 34;
        if (ClipsGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        double width = e.NewSize.Width - ClipsGrid.Padding.Left - ClipsGrid.Padding.Right;
        if (width <= gap) return;
        double slot = Math.Floor(width / Math.Max(1, Math.Floor(width / (minCard + gap))));
        panel.ItemWidth = slot;
        panel.ItemHeight = Math.Round((slot - gap) * 9 / 16) + caption + gap;
    }

    private void Toolbar_Arrange(double width)
    {
        bool narrow = width < 860;
        Grid.SetRow(Filters, narrow ? 1 : 0);
        Grid.SetColumn(Filters, narrow ? 0 : 1);
    }

    private static void SetHover(object sender, bool on)
    {
        if (sender is FrameworkElement { Tag: ClipItem clip }) clip.IsHovered = on;
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e) => SetHover(sender, true);
    private void Card_PointerExited(object sender, PointerRoutedEventArgs e) => SetHover(sender, false);

    private void BuildHint()
    {
        if (_app is null) return;
        HintKeys.Children.Clear();
        void Say(string text) => HintKeys.Children.Add(new TextBlock
        {
            Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = CountText.Foreground
        });
        Say("Press");
        foreach (var key in FormatHelper.FormatHotkeyDisplay(_app.Settings.PrimaryHotkey).Split(" + "))
            HintKeys.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["FlickKeycapStyle"],
                Child = new TextBlock { Text = key, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
            });
        Say($"in any game to save the last {_app.Settings.Seconds} s");
    }

    private void ShortcutsButton_Click(object sender, RoutedEventArgs e) => _ = ShowShortcutsAsync();

    private async Task ShowShortcutsAsync()
    {
        if (_app is null) return;
        (string What, string Keys)[] rows =
        [
            ("Save a clip, in any game", FormatHelper.FormatHotkeyDisplay(_app.Settings.PrimaryHotkey)),
            ("Search", "Ctrl + F"), ("Toggle sidebar", "Ctrl + B"), ("Select clips", "Ctrl + click"), ("Select all", "Ctrl + A"),
            ("Play or pause", "Space"), ("Back or forward 5 s", "\u2190  \u2192"), ("Volume", "\u2191  \u2193"), ("Mute", "M"),
            ("Trim start, trim end", "I  O"), ("Previous or next clip", "PgUp  PgDn"), ("Fullscreen", "F"),
            ("Delete", "Del"), ("Back", "Esc")
        ];
        var list = new StackPanel { Spacing = 10, MinWidth = 340 };
        foreach (var (what, keys) in rows)
        {
            var row = new Grid();
            row.Children.Add(new TextBlock { Text = what });
            row.Children.Add(new TextBlock { Text = keys, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right });
            list.Children.Add(row);
        }
        await new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Keyboard shortcuts", Content = list,
            CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close
        }.ShowAsync();
    }

    private void FilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _filter = sender.SelectedItem?.Tag as string ?? "all";
        ApplyFilterAndSort();
    }

    private void ShowAllButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        FilterBar.SelectedItem = FilterBar.Items[0];
    }

    private async Task LoadCardsAsync()
    {
        _loadingCards = true;
        try
        {
            await Task.Yield(); // let the layout pass finish
            while (_app is not null && _workCts is { } work && _pendingCards.TryDequeue(out var clip))
            {
                if (clip.Thumbnail is not null || ClipsGrid.ContainerFromItem(clip) is null) continue; // loaded or scrolled away
                var ct = work.Token;
                try
                {
                    var info = await Task.Run(() => _app.Ffmpeg.ProbeCachedAsync(clip.FilePath, ct), ct);
                    if (info is not null) ShowInfo(clip, info);
                    var thumb = await Task.Run(() => _app.Ffmpeg.EnsureThumbnailAsync(clip.FilePath, info?.DurationSeconds, ct), ct);
                    if (thumb is not null) clip.Thumbnail = new BitmapImage(new Uri(thumb)) { DecodePixelWidth = 480 };
                }
                catch (OperationCanceledException) { } // a refresh queues its visible cards again
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { _loadingCards = false; }
    }

    private static void ShowInfo(ClipItem clip, ClipMediaInfo info)
    {
        clip.DurationSeconds = info.DurationSeconds;
        clip.CodecBadge = info.VideoCodec.ToUpperInvariant();
        clip.ResolutionBadge = info.Height > 0 ? $"{info.Height}p{(info.Fps >= 1 ? $" {Math.Round(info.Fps)}" : "")}" : "";
        clip.AudioTrackCount = info.AudioTracks.Count;
    }

    /// <summary>Sorting by length is the one view that needs every clip probed.</summary>
    private async Task LoadDurationsAsync(List<ClipItem> clips, CancellationToken ct)
    {
        if (_app is null) return;
        try
        {
            foreach (var clip in clips.Where(c => c.DurationSeconds is null))
                if (await Task.Run(() => _app.Ffmpeg.ProbeCachedAsync(clip.FilePath, ct), ct) is { } info) ShowInfo(clip, info);
        }
        catch (OperationCanceledException) { }
        if (!ct.IsCancellationRequested) ApplyFilterAndSort();
    }

    private void SelectSortCombo(string sort)
    {
        for (int i = 0; i < SortCombo.Items.Count; i++)
        {
            if (SortCombo.Items[i] is ComboBoxItem item && item.Tag as string == sort)
            {
                SortCombo.SelectedIndex = i;
                return;
            }
        }
        SortCombo.SelectedIndex = 0;
    }

    /// <summary>Shows one of the main sidebar's groups.</summary>
    public void ShowGroup(string key)
    {
        if (_selectedGroupKey == key) return;
        _selectedGroupKey = key;
        ApplyFilterAndSort();
    }

    private void UpdateSidebar()
    {
        if (_window is not null) _selectedGroupKey = _window.UpdateSidebar(_allClips);
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        ApplyFilterAndSort();
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSortEvent || _app is null) return;
        if (SortCombo.SelectedItem is ComboBoxItem item && item.Tag is string sort)
        {
            var updated = _app.Settings.Clone();
            updated.LibrarySort = sort;
            _app.SaveSettings(updated);
            RefreshClips();
        }
    }

    private void SelectModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool multi = SelectModeToggle.IsChecked == true;
        ClipsGrid.SelectionMode = multi ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
        ClipsGrid.IsItemClickEnabled = !multi;
        SelectionBar.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        HintBar.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
        if (multi)
        {
            ClipsGrid.SelectionChanged += ClipsGrid_SelectionChanged;
        }
        else
        {
            ClipsGrid.SelectionChanged -= ClipsGrid_SelectionChanged;
        }
        UpdateSelectionUi();
    }

    private void ClipsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionUi();

    private void UpdateSelectionUi()
    {
        int count = ClipsGrid.SelectedItems.Count;
        SelectionCountText.Text = $"{count} selected";
        DeleteSelectedButton.IsEnabled = count > 0;
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e) => ClipsGrid.SelectAll();

    private void CancelSelectionButton_Click(object sender, RoutedEventArgs e) => SelectModeToggle.IsChecked = false;

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ClipsGrid.SelectedItems.OfType<ClipItem>().ToList();
        if (selected.Count == 0) return;
        await ConfirmAndDeleteAsync(selected);
        SelectModeToggle.IsChecked = false;
    }

    private void ClipsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ClipItem clip) return;
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift))
        {
            SelectModeToggle.IsChecked = true;
            ClipsGrid.SelectedItems.Add(clip);
            return;
        }
        _app?.MainWindow?.OpenClip(clip.FilePath, [.. _visibleClips]);
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is ClipItem clip)
            ToggleFavorite(clip);
    }

    private void MenuFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is ClipItem clip)
            ToggleFavorite(clip);
    }

    private void ToggleFavorite(ClipItem clip)
    {
        if (_app is null) return;
        clip.IsFavorite = ClipLibraryService.ToggleFavorite(_app.Settings.OutputFolder, clip.FileName);
        UpdateSidebar();
        if (_selectedGroupKey == ClipLibraryService.FavoritesKey || _filter == "favorites")
            ApplyFilterAndSort();
    }

    private void MenuPlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is ClipItem clip)
            _app?.MainWindow?.OpenClip(clip.FilePath, [.. _visibleClips]);
    }

    private async void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || sender is not FrameworkElement { Tag: ClipItem clip }) return;

        var box = new TextBox
        {
            Text = Path.GetFileNameWithoutExtension(clip.FileName),
            PlaceholderText = "Clip name",
            SelectionStart = 0,
            SelectionLength = Path.GetFileNameWithoutExtension(clip.FileName).Length
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Rename clip",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            ClipLibraryService.RenameClip(_app.Settings.OutputFolder, clip, box.Text);
            _app.MainWindow?.ShowNotification("Clip renamed.", InfoBarSeverity.Success);
            RefreshClips();
        }
        catch (Exception ex)
        {
            _app.MainWindow?.ShowNotification(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void MenuReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipItem clip })
            ClipLibraryService.RevealInExplorer(clip.FilePath);
    }

    private async void MenuCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || sender is not FrameworkElement { Tag: ClipItem clip }) return;
        bool ok = await ClipLibraryService.CopyFileToClipboardAsync(clip.FilePath);
        _app.MainWindow?.ShowNotification(
            ok ? "Copied clip file to clipboard." : "Could not copy clip file.",
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private async void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipItem clip })
            await ConfirmAndDeleteAsync([clip]);
    }

    private async Task ConfirmAndDeleteAsync(List<ClipItem> clips)
    {
        if (_app is null || clips.Count == 0) return;
        var title = clips.Count == 1 ? $"Delete \"{clips[0].FileName}\"?" : $"Delete {clips.Count} clips?";
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = "Selected clips will be moved to the Recycle Bin. You'll have 6 seconds to undo immediately.",
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        _app.MainWindow?.StageTrashWithUndo(clips.Select(c => c.FilePath));
        RefreshClips();
    }

    private async void RunCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null) return;
        var plan = ClipLibraryService.BuildCleanupPlan(_allClips, _app.Settings.CleanupDays, _app.Settings.CleanupGb);
        if (plan.Count == 0)
        {
            _app.MainWindow?.ShowNotification("Nothing to clean up right now. Favorites and newest clip are always kept.", InfoBarSeverity.Informational);
            return;
        }
        await ConfirmAndDeleteAsync(plan);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshClips();
    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_app is not null)
            ClipLibraryService.OpenFolder(_app.Settings.OutputFolder);
    }

    // Dragging belongs to the grid: CanDrag on the card itself swallows the click that opens it.
    private void ClipsGrid_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var paths = e.Items.OfType<ClipItem>().Select(c => c.FilePath).Where(File.Exists).ToList();
        try
        {
            var files = Task.Run(async () =>
            {
                var list = new List<IStorageItem>();
                foreach (var path in paths) list.Add(await StorageFile.GetFileFromPathAsync(path));
                return list;
            }).GetAwaiter().GetResult();
            if (files.Count == 0) { e.Cancel = true; return; }
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            e.Data.SetStorageItems(files);
        }
        catch { e.Cancel = true; }
    }

    private void GridHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(GridHost).Properties;
        if (!props.IsLeftButtonPressed)
            return;

        // Only start rubber-band selection from empty grid space (so cards can still drag or click normally).
        var source = e.OriginalSource as DependencyObject;
        if (IsInsideGridViewItem(source))
            return;

        Focus(FocusState.Programmatic);
        _boxPressed = true;
        _boxPointerId = e.Pointer.PointerId;
        _boxStart = e.GetCurrentPoint(GridHost).Position;
    }

    private void GridHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_boxPressed || e.Pointer.PointerId != _boxPointerId)
            return;
        var cur = e.GetCurrentPoint(GridHost).Position;
        if (!_isBoxDragging)
        {
            if (Math.Abs(cur.X - _boxStart.X) <= 6 && Math.Abs(cur.Y - _boxStart.Y) <= 6) return;
            _isBoxDragging = true;
            GridHost.CapturePointer(e.Pointer);
            SelectionRect.Visibility = Visibility.Visible;
            SelectModeToggle.IsChecked = true;
        }
        SelectItemsIntersecting(UpdateSelectionRect(_boxStart, cur));
        e.Handled = true;
    }

    private void GridHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _boxPressed = false;
        if (!_isBoxDragging || e.Pointer.PointerId != _boxPointerId)
            return;
        EndBoxSelection(e.Pointer);
        e.Handled = true;
    }

    private void GridHost_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _boxPressed = false;
        if (!_isBoxDragging)
            return;
        EndBoxSelection(e.Pointer);
    }

    private void EndBoxSelection(Pointer pointer)
    {
        _isBoxDragging = false;
        SelectionRect.Visibility = Visibility.Collapsed;
        try { GridHost.ReleasePointerCapture(pointer); } catch { }
    }

    private Rect UpdateSelectionRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        double w = Math.Abs(b.X - a.X);
        double h = Math.Abs(b.Y - a.Y);
        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
        return new Rect(x, y, w, h);
    }

    private void SelectItemsIntersecting(Rect marquee)
    {
        ClipsGrid.SelectedItems.Clear();
        for (int i = 0; i < _visibleClips.Count; i++)
        {
            if (ClipsGrid.ContainerFromIndex(i) is not GridViewItem container)
                continue;
            try
            {
                var pt = container.TransformToVisual(GridHost).TransformPoint(new Point(0, 0));
                var bounds = new Rect(pt.X, pt.Y, container.ActualWidth, container.ActualHeight);
                if (Intersects(marquee, bounds))
                    ClipsGrid.SelectedItems.Add(_visibleClips[i]);
            }
            catch { }
        }
        UpdateSelectionUi();
    }

    private static bool Intersects(Rect a, Rect b) =>
        a.X < b.X + b.Width && a.X + a.Width > b.X &&
        a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;

    private static bool IsInsideGridViewItem(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is GridViewItem)
                return true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox or AutoSuggestBox)
            return;

        bool ctrl = IsDown(VirtualKey.Control);
        if (e.Key == VirtualKey.B && ctrl)
        {
            _window?.ToggleSidebar();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.F && ctrl)
        {
            SearchBox.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.F5)
        {
            RefreshClips();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.A && ctrl)
        {
            SelectModeToggle.IsChecked = true;
            ClipsGrid.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete && SelectModeToggle.IsChecked == true && ClipsGrid.SelectedItems.Count > 0)
        {
            DeleteSelectedButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape && SelectModeToggle.IsChecked == true)
        {
            SelectModeToggle.IsChecked = false;
            e.Handled = true;
        }
    }
}
