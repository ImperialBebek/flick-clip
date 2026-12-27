using System.Collections.ObjectModel;
using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Flick.App.Views;

public sealed partial class SettingsPage : Page
{
    private App? _app;
    private bool _loading;
    private bool _bitrateDirty;
    private readonly DispatcherTimer _bitrateDebounceTimer;
    private readonly ObservableCollection<ExtraHotkeyBinding> _extraHotkeys = [];
    private IReadOnlyList<Models.MonitorInfo> _monitors = [];
    private IReadOnlyList<AudioDeviceInfo> _mics = [];

    public SettingsPage()
    {
        InitializeComponent();
        ExtraHotkeysList.ItemsSource = _extraHotkeys;

        _bitrateDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _bitrateDebounceTimer.Tick += BitrateDebounceTimer_Tick;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _app = e.Parameter as App ?? App.CurrentApp;
        LoadFromSettings();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        FlushPendingBitrateChange();
    }

    private void LoadFromSettings()
    {
        if (_app is null) return;
        _loading = true;
        _bitrateDebounceTimer.Stop();
        _bitrateDirty = false;
        BitratePendingText.Visibility = Visibility.Collapsed;

        var s = _app.Settings;

        // Game-window-only mode (distinct from automatic game monitor selection)
        GameWindowToggle.IsOn = s.GameWindow;

        // Monitors
        _monitors = MonitorService.GetMonitors(includeAutoOption: true);
        MonitorCombo.ItemsSource = _monitors.Select(m => m.DisplayLabel).ToList();
        int monIdx = 0;
        for (int i = 0; i < _monitors.Count; i++)
        {
            if (_monitors[i].Index == s.MonitorIndex) { monIdx = i; break; }
        }
        MonitorCombo.SelectedIndex = monIdx;
        UpdateMonitorControlState(s.GameWindow);

        // Microphones
        _mics = AudioDeviceService.GetMicrophones();
        MicDeviceCombo.ItemsSource = _mics.Select(m => m.DisplayLabel).ToList();
        int micIdx = 0;
        for (int i = 0; i < _mics.Count; i++)
        {
            if (string.Equals(_mics[i].Id, s.MicDevice, StringComparison.OrdinalIgnoreCase)) { micIdx = i; break; }
        }
        MicDeviceCombo.SelectedIndex = micIdx;

        PauseWithoutGameToggle.IsOn = s.PauseWithoutGame;
        TestSourceToggle.IsOn = s.TestSource;

        SelectComboTag(DurationCombo, s.Seconds.ToString());
        SelectComboTag(ResolutionCombo, s.MaxHeight.ToString());
        SelectComboTag(FpsCombo, s.Fps.ToString());
        BitrateSlider.Value = Math.Clamp(s.BitrateMbps, 2, 50);
        UpdateBitrateLabels(s.BitrateMbps, s.Seconds, s.Codec);
        SelectComboTag(CodecCombo, s.Codec);
        SelectComboTag(EncoderCombo, s.Encoder);

        SystemAudioToggle.IsOn = s.SystemAudio;
        MicrophoneToggle.IsOn = s.Microphone;
        PerAppAudioToggle.IsOn = s.PerAppAudio;
        TrackGameCheck.IsChecked = s.TrackGame;
        TrackVoiceCheck.IsChecked = s.TrackVoice;
        TrackOtherCheck.IsChecked = s.TrackOther;

        PrimaryHotkeyBox.Text = s.PrimaryHotkey;
        _extraHotkeys.Clear();
        foreach (var h in s.ExtraHotkeys.Take(3))
            _extraHotkeys.Add(new ExtraHotkeyBinding { Combo = h.Combo, Seconds = h.Seconds });
        AddExtraHotkeyButton.IsEnabled = _extraHotkeys.Count < 3;
        UpdateHotkeyConflictBar();

        OutputFolderBox.Text = s.OutputFolder;
        TemplateBox.Text = s.FileTemplate;
        UpdateTemplatePreview(s.FileTemplate);
        CleanupDaysBox.Value = s.CleanupDays;
        CleanupGbBox.Value = s.CleanupGb;

        SelectComboTag(ThemeCombo, s.ThemePreference);
        MinimizeToTrayToggle.IsOn = s.MinimizeToTrayOnClose;
        StartWithWindowsToggle.IsOn = SettingsStore.IsStartupRegistered();
        ToastToggle.IsOn = s.ToastNotifications;
        SoundToggle.IsOn = s.SaveSound;
        CheckUpdatesToggle.IsOn = s.CheckUpdates;

        FfmpegStatusText.Text = _app.Ffmpeg.FfmpegPath is string ff
            ? $"ffmpeg.exe: {ff}"
            : "ffmpeg.exe: Not found (expected beside Flick.exe or in FlickDev\\media\\bin)";
        FfprobeStatusText.Text = _app.Ffmpeg.FfprobePath is string fp
            ? $"ffprobe.exe: {fp}"
            : "ffprobe.exe: Not found (expected beside Flick.exe or in FlickDev\\media\\bin)";

        _loading = false;
    }

    private void UpdateMonitorControlState(bool gameWindowOnly)
    {
        MonitorCombo.IsEnabled = !gameWindowOnly;
        MonitorDescriptionText.Text = gameWindowOnly
            ? "Disabled while Game window only is enabled (uses the active game's window)."
            : "Auto follows the monitor where your game is running, or pick a fixed display.";
    }

    private void UpdateHotkeyConflictBar()
    {
        if (_app?.Tray is { FailedHotkeys.Count: > 0 } tray)
        {
            HotkeyConflictBar.Message =
                $"Could not register: {string.Join(", ", tray.FailedHotkeys.Select(FormatHelper.FormatHotkeyDisplay))}. Another app may already be using it.";
            HotkeyConflictBar.IsOpen = true;
        }
        else
        {
            HotkeyConflictBar.IsOpen = false;
        }
    }

    private static void SelectComboTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static string GetSelectedTag(ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private void GameWindowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _app is null) return;
        UpdateMonitorControlState(GameWindowToggle.IsOn);
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _app is null) return;
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void SettingControl_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _app is null) return;
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void DurationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _app is null) return;
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void BitrateSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading || _app is null || BitrateLabel is null) return;
        int sec = int.TryParse(GetSelectedTag(DurationCombo, "60"), out var s) ? s : 60;
        UpdateBitrateLabels((int)Math.Round(e.NewValue), sec, GetSelectedTag(CodecCombo, "auto"));

        // Debounce disk write + recorder restart so dragging the slider never churns the encoder.
        _bitrateDirty = true;
        BitratePendingText.Visibility = Visibility.Visible;
        _bitrateDebounceTimer.Stop();
        _bitrateDebounceTimer.Start();
    }

    private void BitrateDebounceTimer_Tick(object? sender, object e)
    {
        FlushPendingBitrateChange();
    }

    private void FlushPendingBitrateChange()
    {
        _bitrateDebounceTimer.Stop();
        if (!_bitrateDirty || _app is null)
            return;
        _bitrateDirty = false;
        BitratePendingText.Visibility = Visibility.Collapsed;
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void ApplyBitratePreset(int mbps)
    {
        if (_app is null) return;
        _bitrateDebounceTimer.Stop();
        _bitrateDirty = false;
        BitratePendingText.Visibility = Visibility.Collapsed;

        _loading = true;
        BitrateSlider.Value = mbps;
        _loading = false;
        PersistRecorderSettings(restartIfRunning: true);
    }

    private void PresetLight_Click(object sender, RoutedEventArgs e) => ApplyBitratePreset(8);
    private void PresetHigh_Click(object sender, RoutedEventArgs e) => ApplyBitratePreset(12);
    private void PresetMax_Click(object sender, RoutedEventArgs e) => ApplyBitratePreset(20);

    private void UpdateBitrateLabels(int mbps, int seconds, string codec)
    {
        string preset = mbps switch
        {
            8 => "Light",
            12 => "High",
            20 => "Max",
            _ => "Custom"
        };
        BitrateLabel.Text = $"{mbps} Mbps ({preset})";
        double mb = codec.Equals("av1", StringComparison.OrdinalIgnoreCase)
            ? mbps * 0.6 * seconds / 8.0
            : mbps * seconds / 8.0;
        RamEstimateText.Text = $"Estimated buffer memory: ~{mb:0} MB";
    }

    private void PersistRecorderSettings(bool restartIfRunning)
    {
        if (_app is null) return;
        _bitrateDebounceTimer.Stop();
        _bitrateDirty = false;
        BitratePendingText.Visibility = Visibility.Collapsed;

        var updated = _app.Settings.Clone();
        updated.GameWindow = GameWindowToggle.IsOn;
        if (MonitorCombo.SelectedIndex >= 0 && MonitorCombo.SelectedIndex < _monitors.Count)
            updated.MonitorIndex = _monitors[MonitorCombo.SelectedIndex].Index;
        if (MicDeviceCombo.SelectedIndex >= 0 && MicDeviceCombo.SelectedIndex < _mics.Count)
            updated.MicDevice = _mics[MicDeviceCombo.SelectedIndex].Id;

        updated.PauseWithoutGame = PauseWithoutGameToggle.IsOn;
        updated.TestSource = TestSourceToggle.IsOn;
        updated.Seconds = int.TryParse(GetSelectedTag(DurationCombo, "60"), out var sec) ? sec : 60;
        updated.MaxHeight = int.TryParse(GetSelectedTag(ResolutionCombo, "1080"), out var h) ? h : 1080;
        updated.Fps = int.TryParse(GetSelectedTag(FpsCombo, "60"), out var fps) ? fps : 60;
        updated.BitrateMbps = (int)Math.Round(BitrateSlider.Value);
        updated.Codec = GetSelectedTag(CodecCombo, "auto");
        updated.Encoder = GetSelectedTag(EncoderCombo, "auto");
        updated.SystemAudio = SystemAudioToggle.IsOn;
        updated.Microphone = MicrophoneToggle.IsOn;
        updated.PerAppAudio = PerAppAudioToggle.IsOn;
        updated.TrackGame = TrackGameCheck.IsChecked == true;
        updated.TrackVoice = TrackVoiceCheck.IsChecked == true;
        updated.TrackOther = TrackOtherCheck.IsChecked == true;

        UpdateBitrateLabels(updated.BitrateMbps, updated.Seconds, updated.Codec);
        _app.SaveSettings(updated, restartIfRunning);
    }

    private void UiSetting_Changed(object sender, RoutedEventArgs e) => SaveUiSettings();
    private void UiSetting_Changed(object sender, SelectionChangedEventArgs e) => SaveUiSettings();

    private void SaveUiSettings()
    {
        if (_loading || _app is null) return;
        var updated = _app.Settings.Clone();
        updated.ThemePreference = GetSelectedTag(ThemeCombo, "System");
        updated.MinimizeToTrayOnClose = MinimizeToTrayToggle.IsOn;
        updated.ToastNotifications = ToastToggle.IsOn;
        updated.SaveSound = SoundToggle.IsOn;
        updated.CheckUpdates = CheckUpdatesToggle.IsOn;
        _app.SaveSettings(updated);
    }

    private void StartWithWindowsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _app is null) return;
        bool want = StartWithWindowsToggle.IsOn;
        bool ok = SettingsStore.SetStartupRegistration(want);
        if (!ok)
        {
            _loading = true;
            StartWithWindowsToggle.IsOn = SettingsStore.IsStartupRegistered();
            _loading = false;
            _app.MainWindow?.ShowNotification("Could not update Windows startup entry.", InfoBarSeverity.Warning);
            return;
        }
        var updated = _app.Settings.Clone();
        updated.StartWithWindows = want;
        _app.SaveSettings(updated);
    }

    private void ApplyHotkeys_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null) return;
        var combo = PrimaryHotkeyBox.Text.Trim().ToLowerInvariant();
        if (!TrayAndHotkeyService.TryParseHotkey(combo, out _, out _))
        {
            _app.MainWindow?.ShowNotification("Invalid hotkey format. Try e.g. alt+s or ctrl+shift+r.", InfoBarSeverity.Warning);
            return;
        }
        var updated = _app.Settings.Clone();
        updated.PrimaryHotkey = combo;
        updated.ExtraHotkeys = [.. _extraHotkeys];
        _app.SaveSettings(updated);
        UpdateHotkeyConflictBar();

        _app.MainWindow?.ShowNotification(
            _app.Tray is { FailedHotkeys.Count: > 0 } t
                ? $"Saved, but failed to register: {string.Join(", ", t.FailedHotkeys)}"
                : $"Hotkeys updated ({FormatHelper.FormatHotkeyDisplay(combo)}).",
            _app.Tray is { FailedHotkeys.Count: > 0 } ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }

    private void AddExtraHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || _extraHotkeys.Count >= 3) return;
        var combo = NewExtraComboBox.Text.Trim().ToLowerInvariant();
        if (!TrayAndHotkeyService.TryParseHotkey(combo, out _, out _))
        {
            _app.MainWindow?.ShowNotification("Invalid extra hotkey (try e.g. ctrl+alt+s).", InfoBarSeverity.Warning);
            return;
        }
        if (combo == _app.Settings.PrimaryHotkey.ToLowerInvariant() ||
            _extraHotkeys.Any(h => h.Combo.Equals(combo, StringComparison.OrdinalIgnoreCase)))
        {
            _app.MainWindow?.ShowNotification("That hotkey is already in use.", InfoBarSeverity.Warning);
            return;
        }
        int secs = double.IsNaN(NewExtraSecsBox.Value) ? 15 : (int)Math.Clamp(NewExtraSecsBox.Value, 15, 300);
        _extraHotkeys.Add(new ExtraHotkeyBinding { Combo = combo, Seconds = secs });
        NewExtraComboBox.Text = "";
        AddExtraHotkeyButton.IsEnabled = _extraHotkeys.Count < 3;

        var updated = _app.Settings.Clone();
        updated.ExtraHotkeys = [.. _extraHotkeys];
        _app.SaveSettings(updated);
        UpdateHotkeyConflictBar();
    }

    private void RemoveExtraHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null || sender is not FrameworkElement { Tag: ExtraHotkeyBinding binding }) return;
        _extraHotkeys.Remove(binding);
        AddExtraHotkeyButton.IsEnabled = _extraHotkeys.Count < 3;

        var updated = _app.Settings.Clone();
        updated.ExtraHotkeys = [.. _extraHotkeys];
        _app.SaveSettings(updated);
        UpdateHotkeyConflictBar();
    }

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_app?.MainWindow is null) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        var hwnd = WindowNative.GetWindowHandle(_app.MainWindow);
        InitializeWithWindow.Initialize(picker, hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        OutputFolderBox.Text = folder.Path;
        var updated = _app.Settings.Clone();
        updated.OutputFolder = folder.Path;
        _app.SaveSettings(updated, restartRecorderIfRunning: true);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_app is not null)
            ClipLibraryService.OpenFolder(_app.Settings.OutputFolder);
    }

    private void TemplateBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTemplatePreview(TemplateBox.Text);
    }

    private void UpdateTemplatePreview(string? template)
    {
        var err = FormatHelper.ValidateTemplate(template);
        TemplatePreviewText.Text = err is null
            ? $"Preview: {FormatHelper.PreviewTemplate(template)}"
            : $"Invalid template: {err}";
    }

    private void SaveTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_app is null) return;
        var err = FormatHelper.ValidateTemplate(TemplateBox.Text);
        if (err is not null)
        {
            _app.MainWindow?.ShowNotification($"Invalid file name template: {err}", InfoBarSeverity.Warning);
            return;
        }
        var updated = _app.Settings.Clone();
        updated.FileTemplate = TemplateBox.Text.Trim();
        _app.SaveSettings(updated, restartRecorderIfRunning: true);
        _app.MainWindow?.ShowNotification("File name template saved.", InfoBarSeverity.Success);
    }

    private void CleanupBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || _app is null) return;
        var updated = _app.Settings.Clone();
        updated.CleanupDays = double.IsNaN(CleanupDaysBox.Value) ? 0 : Math.Max(0, (int)CleanupDaysBox.Value);
        updated.CleanupGb = double.IsNaN(CleanupGbBox.Value) ? 0 : Math.Max(0, (int)CleanupGbBox.Value);
        _app.SaveSettings(updated);
    }
}
