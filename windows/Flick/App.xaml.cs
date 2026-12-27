using System.Runtime.InteropServices;
using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Flick.App.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Flick.App;

public partial class App : Application
{
    public static App? CurrentApp { get; private set; }
    public static StartupOptions CurrentStartupOptions { get; private set; } = new();

    public AppSettings Settings { get; private set; }
    public RecorderController Recorder { get; }
    public ClipLibraryService Library { get; }
    public FfmpegService Ffmpeg { get; }
    public TrayAndHotkeyService? Tray { get; private set; }
    public SingleInstanceService? SingleInstance { get; private set; }
    public MainWindow? MainWindow { get; private set; }
    public DispatcherQueue? UiDispatcher { get; private set; }

    private bool _isExiting;
    private readonly AppSettings _savedSettings;
    private string? _announcedGame;
    private bool _errorShown;
    private DispatcherTimer? _retryTimer;

    public event Action? SettingsChanged;

    internal static void LogFailure(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.AppDataFolder);
            File.AppendAllText(Path.Combine(SettingsStore.AppDataFolder, "last-error.log"), ex + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public App()
    {
        UnhandledException += (_, e) => LogFailure(e.Exception);
        CurrentApp = this;
        InitializeComponent();

        _savedSettings = SettingsStore.Load();
        Settings = _savedSettings.Clone();
        ApplyStartupOverrides(CurrentStartupOptions);

        // Keep startup toggle synced with actual registry state (never auto-registers).
        Settings.StartWithWindows = SettingsStore.IsStartupRegistered();

        Recorder = new RecorderController();
        Library = new ClipLibraryService();
        Ffmpeg = new FfmpegService();
    }

    /// <summary>
    /// Public entry point exposed for <c>windows/Support</c> CLI integration.
    /// Handles single-instance forwarding before spinning up the WinUI runtime.
    /// </summary>
    public static int Run(StartupOptions options, SingleInstanceService? existingInstance = null)
    {
        CurrentStartupOptions = options ?? new StartupOptions();

        var instance = existingInstance ?? new SingleInstanceService();
        if (!instance.IsPrimaryInstance)
        {
            string cmd = !string.IsNullOrWhiteSpace(CurrentStartupOptions.OpenClipPath)
                ? $"open:{CurrentStartupOptions.OpenClipPath}"
                : (CurrentStartupOptions.ReselectMonitor ? "reselect" : "library");
            SingleInstanceService.TrySendCommand(cmd, out _);
            instance.Dispose();
            return 0;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App { SingleInstance = instance };
            app.UiDispatcher = DispatcherQueue.GetForCurrentThread();
        });
        return 0;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try { Launch(); }
        catch (Exception ex) { LogFailure(ex); throw; }
    }

    private void Launch()
    {
        UiDispatcher ??= DispatcherQueue.GetForCurrentThread();

        if (!CurrentStartupOptions.Headless || !CurrentStartupOptions.NoHotkey)
        {
            ConfigureTray();
            if (!CurrentStartupOptions.Headless && Settings.CheckUpdates && Settings.FirstRunCompleted)
                _ = Updates.CheckDailyAsync(SettingsStore.AppDataFolder, message => Tray?.ShowBalloon("Flick", message));
        }
        StartSession();
    }

    private void ConfigureTray()
    {
        Tray = new TrayAndHotkeyService(showIcon: !CurrentStartupOptions.Headless);
        Tray.OpenRequested += () => UiDispatcher?.TryEnqueue(ShowMainWindow);
        Tray.ToggleRecordingRequested += () => UiDispatcher?.TryEnqueue(async () => await ToggleRecordingAsync());
        Tray.SaveRequested += secs => UiDispatcher?.TryEnqueue(async () => await SaveClipAsync(secs));
        Tray.OpenFolderRequested += () => UiDispatcher?.TryEnqueue(() => ClipLibraryService.OpenFolder(Settings.OutputFolder));
        Tray.QuitRequested += () => UiDispatcher?.TryEnqueue(async () => await ExitApplicationAsync());

        RefreshHotkeys();

    }

    private void StartSession()
    {
        if (SingleInstance is not null)
        {
            SingleInstance.CommandReceived += cmd => HandleRawIpcCommandAsync(cmd);
            SingleInstance.StartServer();
        }

        // Opening Flick is all it takes: it looks for a game from here on.
        Recorder.StateChanged += () => UiDispatcher?.TryEnqueue(OnRecorderStateChanged);
        _ = StartRecordingAsync();

        if (CurrentStartupOptions.Headless) return;

        // On login, defer all XAML pages, thumbnails and player resources until
        // the first explicit request to open the library.
        if (!CurrentStartupOptions.StartInBackground || !Settings.FirstRunCompleted ||
            CurrentStartupOptions.ReselectMonitor || CurrentStartupOptions.OpenClipPath is not null)
            ShowMainWindow();

        if (!string.IsNullOrWhiteSpace(CurrentStartupOptions.OpenClipPath))
            MainWindow?.OpenClip(CurrentStartupOptions.OpenClipPath);
        else if (CurrentStartupOptions.ReselectMonitor)
            MainWindow?.NavigateTo("settings");
    }

    private void ApplyStartupOverrides(StartupOptions opts)
    {
        opts.ApplyOverrides?.Invoke(Settings);
        if (!string.IsNullOrWhiteSpace(opts.HotkeyOverride))
            Settings.PrimaryHotkey = opts.HotkeyOverride;
        if (opts.TestSource)
            Settings.TestSource = true;
    }

    private Task<string> HandleRawIpcCommandAsync(string raw)
    {
        var trimmed = raw.Trim();
        int? lastSeconds = null;
        string cmd = trimmed;

        if (trimmed.StartsWith("save:", StringComparison.OrdinalIgnoreCase))
        {
            cmd = "save";
            if (int.TryParse(trimmed[5..], out var s) && s > 0)
                lastSeconds = s;
        }
        return HandleCommandAsync(cmd, lastSeconds);
    }

    /// <summary>
    /// Handles CLI / IPC commands on the UI dispatcher:
    /// <c>save</c>, <c>pause</c>, <c>resume</c>, <c>quit</c>, <c>library</c>, <c>status</c>, <c>reselect</c>, <c>open:&lt;path&gt;</c>.
    /// Exposed publicly for <c>windows/Support</c> integration.
    /// </summary>
    public Task<string> HandleCommandAsync(string command, int? lastSeconds = null)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Execute() => _ = ExecuteOnUiAsync(command, lastSeconds, tcs);

        if (UiDispatcher is null || UiDispatcher.HasThreadAccess)
            Execute();
        else
            if (!UiDispatcher.TryEnqueue(Execute)) tcs.TrySetResult("ERROR: Flick is shutting down.");

        return tcs.Task;
    }

    private async Task ExecuteOnUiAsync(string command, int? lastSeconds, TaskCompletionSource<string> tcs)
    {
        try
        {
            var normalized = (command ?? "").Trim();
            if (normalized.StartsWith("open:", StringComparison.OrdinalIgnoreCase))
            {
                var path = normalized[5..].Trim();
                ShowMainWindow();
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    MainWindow?.OpenClip(path);
                    tcs.TrySetResult("OPENED");
                }
                else
                {
                    tcs.TrySetResult("ERROR: Clip not found");
                }
                return;
            }

            switch (normalized.ToLowerInvariant())
            {
                case "save":
                    if (SaveBlocker() is { } blocker)
                    {
                        tcs.TrySetResult($"ERROR: {blocker}");
                        return;
                    }
                    var savedPath = await SaveClipAsync(lastSeconds);
                    tcs.TrySetResult(savedPath is not null ? $"SAVED: {savedPath}" : $"ERROR: {Recorder.LastError ?? "Save failed"}");
                    break;

                case "pause":
                    if (Recorder.IsRunning)
                        await PauseRecordingAsync();
                    tcs.TrySetResult("PAUSED");
                    break;

                case "resume":
                    var ok = await StartRecordingAsync();
                    tcs.TrySetResult(ok ? "RECORDING" : $"ERROR: {Recorder.LastError ?? "Failed to start"}");
                    break;

                case "quit":
                    tcs.TrySetResult("QUITTING");
                    await ExitApplicationAsync();
                    break;

                case "library":
                    ShowMainWindow();
                    MainWindow?.NavigateTo("clips");
                    tcs.TrySetResult("OK");
                    break;

                case "reselect":
                    ShowMainWindow();
                    MainWindow?.NavigateTo("settings");
                    tcs.TrySetResult("OK");
                    break;

                case "status":
                    tcs.TrySetResult($"{Recorder.State.ToString().ToLowerInvariant()} | buffered={Recorder.BufferedSeconds:0.0}s | {Recorder.StateDetail}");
                    break;

                default:
                    tcs.TrySetResult($"ERROR: Unknown command '{normalized}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            LogFailure(ex);
            tcs.TrySetResult($"ERROR: {ex.Message}");
        }
    }

    public void RefreshHotkeys()
    {
        Tray?.RegisterHotkeys(Settings.PrimaryHotkey, Settings.ExtraHotkeys, CurrentStartupOptions.NoHotkey);
        MainWindow?.RefreshHotkeyWarning();
    }

    public void SaveSettings(AppSettings updated, bool restartRecorderIfRunning = false)
    {
        updated.Normalize();
        // Persist only changes made in the UI. Copying the entire runtime
        // object would silently persist --test-source, --output and other flags.
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!property.CanWrite) continue;
            var value = property.GetValue(updated);
            if (!Equals(value, property.GetValue(Settings))) property.SetValue(_savedSettings, value);
        }
        Settings = updated;
        SettingsStore.Save(_savedSettings);
        RefreshHotkeys();
        MainWindow?.ApplyTheme();
        SettingsChanged?.Invoke();

        if (!restartRecorderIfRunning) return;
        if (Recorder.IsRunning) _ = Recorder.RestartIfRunningAsync(Settings);
        else if (Recorder.State == RecorderState.Error) _ = StartRecordingAsync();
    }

    private void OnRecorderStateChanged()
    {
        if (_isExiting) return;
        var state = Recorder.State;
        Tray?.UpdateState(Recorder.IsRunning, state == RecorderState.Recording, Recorder.StateLabel);
        MainWindow?.RefreshStatusUi();

        switch (state)
        {
            case RecorderState.Recording:
                _errorShown = false;
                if (Recorder.CurrentGame is { } game && game != _announcedGame)
                {
                    _announcedGame = game;
                    if (Settings.ToastNotifications) Tray?.ShowBalloon($"Recording {game}", SaveHint());
                }
                break;
            case RecorderState.Waiting or RecorderState.Paused:
                _errorShown = false;
                _announcedGame = null;
                break;
            case RecorderState.Error:
                if (!_errorShown && Settings.ToastNotifications)
                    Tray?.ShowBalloon("Flick is not recording", Recorder.StateDetail, isError: true);
                _errorShown = true;
                // Once running, the engine retries by itself. A failed start needs a push.
                if (!Recorder.IsRunning) ScheduleRetry();
                break;
        }
    }

    private string SaveHint()
    {
        var key = FormatHelper.FormatHotkeyDisplay(Settings.PrimaryHotkey);
        return Tray is { PrimaryHotkeyRegistered: false } && !CurrentStartupOptions.NoHotkey
            ? $"{key} is used by another app. Choose another hotkey in Settings."
            : $"Press {key} to save the last {Settings.Seconds} seconds.";
    }

    private void ScheduleRetry()
    {
        if (_retryTimer is null)
        {
            _retryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _retryTimer.Tick += (_, _) =>
            {
                _retryTimer.Stop();
                if (!_isExiting && !Recorder.IsRunning && Recorder.State == RecorderState.Error) _ = StartRecordingAsync();
            };
        }
        _retryTimer.Stop();
        _retryTimer.Start();
    }

    public Task<bool> StartRecordingAsync() =>
        Recorder.IsRunning ? Task.FromResult(true) : Recorder.StartAsync(Settings);

    public Task PauseRecordingAsync() => Recorder.StopAsync(asPause: true);

    public Task ToggleRecordingAsync() => Recorder.IsRunning ? PauseRecordingAsync() : StartRecordingAsync();

    /// <summary>Why a clip can't be saved right now, or null if it can.</summary>
    private string? SaveBlocker() => Recorder.State switch
    {
        RecorderState.Recording => null,
        RecorderState.Waiting => "No game is running, so there is nothing to save yet.",
        RecorderState.Paused => "Flick is paused. Resume it to save clips.",
        RecorderState.Error => Recorder.StateDetail,
        _ => "Flick is still starting."
    };

    public async Task<string?> SaveClipAsync(int? lastSeconds = null)
    {
        if (SaveBlocker() is { } blocker)
        {
            if (Settings.ToastNotifications) Tray?.ShowBalloon("No clip saved", blocker);
            MainWindow?.ShowNotification(blocker, InfoBarSeverity.Warning);
            return null;
        }

        var path = await Recorder.SaveAsync(lastSeconds);
        if (path is not null)
        {
            if (Settings.SaveSound && !CurrentStartupOptions.Headless)
                NativeMethods.PlaySaveBlip();
            var label = lastSeconds.HasValue ? $"Saved last {lastSeconds.Value}s" : "Clip saved";
            if (Settings.ToastNotifications)
                Tray?.ShowBalloon(label, Path.GetFileName(path));
            MainWindow?.ShowNotification($"{label}: {Path.GetFileName(path)}", InfoBarSeverity.Success);
            MainWindow?.RefreshLibrary();
            if (Settings.CleanupDays > 0 || Settings.CleanupGb > 0)
                await CleanUpAsync(path);
        }
        else
        {
            var err = Recorder.LastError ?? "Failed to save clip.";
            if (Settings.ToastNotifications)
                Tray?.ShowBalloon("Save failed", err, isError: true);
            MainWindow?.ShowNotification(err, InfoBarSeverity.Error);
        }
        return path;
    }

    private async Task CleanUpAsync(string saved)
    {
        var folder = Settings.OutputFolder;
        var days = Settings.CleanupDays;
        var gb = Settings.CleanupGb;
        try
        {
            // Only apply retention to the selected local folder. A one-off
            // command-line destination must never inherit another folder's limits.
            if (!string.Equals(SettingsStore.Load().OutputFolder, folder, StringComparison.OrdinalIgnoreCase)
                || folder.StartsWith(@"\\") || new DriveInfo(folder).DriveType != DriveType.Fixed)
                return;
            var plan = await Task.Run(() => ClipLibraryService.BuildCleanupPlan(
                Library.ListClips(folder, "newest"), days, gb));
            var favorites = ClipLibraryService.LoadFavorites(folder);
            foreach (var clip in plan)
            {
                if (favorites.Contains(clip.FileName) || string.Equals(clip.FilePath, saved, StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(clip.FilePath);
                if (!info.Exists || info.LastWriteTimeUtc != clip.Modified || info.Length != clip.Bytes
                    || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (!NativeMethods.SendToRecycleBin(info.FullName))
                    throw new IOException($"Could not recycle {clip.FileName}.");
            }
            if (plan.Count > 0) MainWindow?.RefreshLibrary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MainWindow?.ShowNotification($"Clip saved. Cleanup failed. {ex.Message}", InfoBarSeverity.Warning);
        }
    }

    public void ShowMainWindow()
    {
        if (MainWindow is null)
        {
            MainWindow = new MainWindow(this);
            MainWindow.Closed += MainWindow_Closed;
        }
        MainWindow.ShowFromTray();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        if (_isExiting) return;
        args.Handled = true;
        if (Settings.MinimizeToTrayOnClose) MainWindow?.HideToTray();
        else _ = ExitApplicationAsync();
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExiting)
            return;
        _isExiting = true;

        try { MainWindow?.ReleaseAllResources(); } catch { }
        try { Library.FlushAllPendingToRecycleBin(); } catch { }
        try { await Recorder.DisposeAsync(); } catch { }
        try { Tray?.Dispose(); } catch { }
        try { SingleInstance?.Dispose(); } catch { }

        Exit();
    }
}

