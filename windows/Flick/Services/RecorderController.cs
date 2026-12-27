using Flick.App.Models;

namespace Flick.App.Services;

public enum RecorderState { Starting, Waiting, Recording, Paused, Error }

/// <summary>
/// Thread-safe coordinator around <see cref="Flick.IRecorder"/> (<see cref="Flick.ReplayRecorder"/>).
/// </summary>
public sealed class RecorderController : IAsyncDisposable
{
    private readonly Flick.ReplayRecorder _recorder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public bool IsRunning => SafeGet(() => _recorder.IsRunning, false);
    public double BufferedSeconds => SafeGet(() => _recorder.BufferedSeconds, 0);
    public string Status => SafeGet(() => _recorder.Status, "Idle");
    public string? CurrentGame => _recorder.CurrentGame;
    public bool IsPaused { get; private set; }

    public RecorderState State
    {
        get
        {
            if (!IsRunning)
                return IsPaused ? RecorderState.Paused : LastError is null ? RecorderState.Starting : RecorderState.Error;
            if (_recorder.ActiveCodec is not null) return RecorderState.Recording;
            var status = Status;
            return status.StartsWith("Error", StringComparison.Ordinal) ? RecorderState.Error
                : status.StartsWith("Waiting", StringComparison.Ordinal) ? RecorderState.Waiting
                : RecorderState.Starting;
        }
    }

    /// <summary>One short line for the sidebar and tray.</summary>
    public string StateLabel => State switch
    {
        RecorderState.Recording => $"Recording {CurrentGame ?? "screen"}",
        RecorderState.Waiting => "Waiting for a game",
        RecorderState.Paused => "Paused",
        RecorderState.Error => "Not recording",
        _ => "Starting"
    };

    /// <summary>The reason behind <see cref="StateLabel"/>, with encoder and audio warnings.</summary>
    public string StateDetail => State switch
    {
        RecorderState.Paused => "Paused. The replay buffer is empty.",
        RecorderState.Error => IsRunning ? Status : LastError ?? "Not recording",
        _ => Status
    };

    public string? LastError { get; private set; }
    public string? LastSavedPath { get; private set; }

    public event Action? StateChanged;

    public RecorderController()
    {
        _recorder = new Flick.ReplayRecorder();
        _recorder.StatusChanged += () => StateChanged?.Invoke();
    }

    public async Task<bool> StartAsync(AppSettings settings)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            LastError = null;
            IsPaused = false;
            var recSettings = settings.ToRecorderSettings();
            Directory.CreateDirectory(recSettings.OutputFolder);
            await _recorder.StartAsync(recSettings).ConfigureAwait(false);
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StateChanged?.Invoke();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(bool asPause = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            LastError = null;
            await _recorder.StopAsync().ConfigureAwait(false);
            IsPaused = asPause;
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StateChanged?.Invoke();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartIfRunningAsync(AppSettings settings)
    {
        if (!IsRunning)
            return;
        if (await _recorder.TryResizeAsync(settings.ToRecorderSettings()))
            return;
        await StopAsync(asPause: false).ConfigureAwait(false);
        await StartAsync(settings).ConfigureAwait(false);
    }

    public async Task<string?> SaveAsync(int? lastSeconds = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_recorder.IsRunning)
            {
                LastError = "Recorder is not running.";
                StateChanged?.Invoke();
                return null;
            }
            LastError = null;
            var path = await _recorder.SaveAsync(lastSeconds).ConfigureAwait(false);
            LastSavedPath = path;
            StateChanged?.Invoke();
            return path;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StateChanged?.Invoke();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static T SafeGet<T>(Func<T> getter, T fallback)
    {
        try { return getter(); }
        catch { return fallback; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _recorder.DisposeAsync().ConfigureAwait(false);
        }
        catch { }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
