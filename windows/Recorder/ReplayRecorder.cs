using System.Diagnostics;

namespace Flick;

public sealed record MonitorInfo(int Index, string Name, int Width, int Height, bool Primary);

public sealed record MicrophoneInfo(string Id, string Name, bool Default);

/// <summary>
/// The instant replay engine: hardware-encoded video and PCM audio held in RAM,
/// written to disk only by <see cref="SaveAsync"/>.
/// </summary>
public sealed class ReplayRecorder : IRecorder
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Games _games = new();
    private readonly Func<Game?> _detect;
    private readonly SizeWatch _size = new();
    private IntPtr _window, _monitor;
    private RecorderSettings? _settings;
    private volatile VideoCapture? _video;
    private volatile AudioMixer? _audio;
    private CancellationTokenSource? _cancel;
    private Task _supervisor = Task.CompletedTask;
    private volatile string _status = "Stopped";
    private volatile Game? _game;
    private int _output, _failures, _saving;
    private long _retryAt;
    private bool _disposed;

    public ReplayRecorder() => _detect = _games.Detect;

    /// <summary>Lets tests decide which game is running.</summary>
    internal ReplayRecorder(Func<Game?> detect) => _detect = detect;

    /// <summary>True between StartAsync and StopAsync, also while waiting for a game.</summary>
    public bool IsRunning => _settings != null;

    public double BufferedSeconds => _video?.Ring.Seconds ?? 0;

    public string Status => _status;

    /// <summary>Raised, on any thread, when <see cref="Status"/> changes.</summary>
    public event Action? StatusChanged;

    private void SetStatus(string status)
    {
        if (_status == status) return;
        _status = status;
        StatusChanged?.Invoke();
    }

    /// <summary>The detected game's name, used for the next clip's file name.</summary>
    public string? CurrentGame => _game?.Name;

    /// <summary>"av1" or "h264" while capturing.</summary>
    public string? ActiveCodec => _video is { } v ? v.Encoder.Av1 ? "av1" : "h264" : null;

    /// <summary>Monitors that can be chosen as <see cref="RecorderSettings.MonitorIndex"/>.</summary>
    public static IReadOnlyList<MonitorInfo> ListMonitors() =>
        Monitors.List().Select((m, i) => new MonitorInfo(i, m.Name, m.Width, m.Height, m.Primary)).ToList();

    /// <summary>Microphones that can be chosen as <see cref="RecorderSettings.MicDevice"/>.</summary>
    public static IReadOnlyList<MicrophoneInfo> ListMicrophones()
    {
        var chosen = Wasapi.DefaultId(Wasapi.Capture);
        var list = new List<MicrophoneInfo>();
        foreach (var device in Wasapi.Devices(Wasapi.Capture))
            if (device.GetId(out var id) == 0) list.Add(new(id, Wasapi.Name(device), id == chosen));
        return list;
    }

    // Off the caller's thread: device and library probing must not stall a UI.
    public Task StartAsync(RecorderSettings settings) => Task.Run(() => StartCoreAsync(settings));

    public Task StopAsync() => Task.Run(StopCoreAsync);

    private async Task StartCoreAsync(RecorderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Validate(settings);
        await StopCoreAsync();
        await _gate.WaitAsync();
        try
        {
            if (_settings != null) throw new InvalidOperationException("the recorder is already running");
            FFmpeg.Find();
            _settings = settings;
            SetStatus("Starting");
            _failures = 0;
            _retryAt = 0;
            _game = settings.TestSource ? null : _detect();
            if (!Waiting(settings)) await StartCaptureAsync(settings);
            UpdateStatus();
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            _supervisor = Task.Run(() => SuperviseAsync(token));
        }
        catch (Exception e)
        {
            await StopCaptureAsync();
            _settings = null;
            SetStatus($"Error: {e.Message}");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        CancellationTokenSource? cancel;
        Task supervisor;
        await _gate.WaitAsync();
        try
        {
            (cancel, _cancel) = (_cancel, null);
            (supervisor, _supervisor) = (_supervisor, Task.CompletedTask);
            cancel?.Cancel();
        }
        finally
        {
            _gate.Release();
        }
        await supervisor;
        cancel?.Dispose();
        await _gate.WaitAsync();
        try
        {
            if (_settings == null) return;
            await StopCaptureAsync();
            _settings = null;
            _game = null;
            SetStatus("Stopped");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> SaveAsync(int? lastSeconds = null)
    {
        if (lastSeconds is <= 0) throw new ArgumentOutOfRangeException(nameof(lastSeconds));
        if (Interlocked.Exchange(ref _saving, 1) == 1) throw new InvalidOperationException("a clip is already being saved");
        try
        {
            var settings = _settings ?? throw new InvalidOperationException("the recorder is not running");
            var audio = _audio;
            var snapshot = _video?.Ring.Snapshot(lastSeconds)
                ?? throw new InvalidOperationException(Idle(settings)
                    ? "no game is running" : "the buffer is still empty");
            var name = ClipNames.Render(settings.FileTemplate, _game?.Name, DateTime.Now);
            return await Task.Run(() => ClipWriter.WriteAsync(snapshot, audio?.Tracks ?? [], settings.OutputFolder, name)).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _saving, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await StopAsync();
        _disposed = true;
    }

    private static void Validate(RecorderSettings s)
    {
        if (s.Seconds is < 1 or > 600) throw new ArgumentOutOfRangeException(nameof(s), "Seconds must be 1 to 600");
        if (s.Fps is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(s), "Fps must be 1 to 240");
        if (s.BitrateMbps is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(s), "BitrateMbps must be 1 to 200");
        if (s.MaxHeight is < 0 or > 4320 || s.MaxHeight % 2 != 0) throw new ArgumentOutOfRangeException(nameof(s), "MaxHeight must be 0 or an even height");
        if (s.MonitorIndex < -1) throw new ArgumentOutOfRangeException(nameof(s), "MonitorIndex must be -1 or a monitor");
        VideoCapture.Candidates(s); // rejects unknown encoder and codec names
    }

    private static bool WindowMode(RecorderSettings settings) => settings.GameWindow && !settings.TestSource;

    private bool Idle(RecorderSettings settings) =>
        !settings.TestSource && _game == null && (settings.PauseWithoutGame || settings.GameWindow);

    // A minimized window delivers no frames, so starting on it could only fail.
    private bool Waiting(RecorderSettings settings) =>
        Idle(settings) || (WindowMode(settings) && _video == null && Games.IsMinimized(_game!.Window));

    private bool MonitorChanged(RecorderSettings settings)
    {
        // Enumerating DXGI is only worth it when the window actually changed monitors.
        if (_game == null || Monitors.HandleOf(_game.Window) == _monitor) return false;
        _monitor = Monitors.HandleOf(_game.Window);
        return ChooseOutput(settings) != _output;
    }

    private int ChooseOutput(RecorderSettings settings)
    {
        if (settings.TestSource) return 0;
        if (settings.MonitorIndex >= 0) return settings.MonitorIndex;
        // Follow the game; without one stay where we are.
        if (_game is { } game && Monitors.IndexOf(game.Window) is { } index) return index;
        return _video != null ? _output : Monitors.PrimaryIndex();
    }

    private static long BufferLimit(RecorderSettings settings) =>
        settings.BitrateMbps * 125_000L * settings.Seconds * 2 + 32_000_000;

    public async Task<bool> TryResizeAsync(RecorderSettings next)
    {
        Validate(next);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_settings is not { } current || (current with { Seconds = next.Seconds }) != next)
                return false;
            _settings = next;
            _video?.Ring.Resize(next.Seconds, BufferLimit(next));
            return true;
        }
        finally { _gate.Release(); }
    }

    private async Task StartCaptureAsync(RecorderSettings settings, string? preferred = null)
    {
        _window = IntPtr.Zero;
        if (WindowMode(settings))
        {
            _window = _game?.Window ?? IntPtr.Zero;
            if (!Games.Exists(_window)) throw new InvalidOperationException("the game window is gone");
            _size.Reset(Games.ClientSize(_window));
        }
        else
        {
            _output = ChooseOutput(settings);
            _monitor = _game is { } game ? Monitors.HandleOf(game.Window) : IntPtr.Zero;
        }
        var maxBytes = BufferLimit(settings);
        _audio ??= new AudioMixer(settings);
        _audio.Update(_games.IsGame);
        _video = await VideoCapture.StartAsync(settings, _output,
            () => new VideoRing(settings.Seconds, settings.Fps, maxBytes), preferred, _window);
    }

    private async Task StopCaptureAsync()
    {
        var (video, audio) = (_video, _audio);
        _video = null;
        _audio = null;
        if (video != null) await video.DisposeAsync();
        audio?.Dispose();
    }

    private async Task SuperviseAsync(CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancel))
            {
                await _gate.WaitAsync(cancel);
                try
                {
                    if (_settings is { } settings) await TickAsync(settings);
                }
                catch (Exception e)
                {
                    // Keep trying: a locked desktop or a mode switch passes.
                    Trace.TraceWarning($"recorder: {e}");
                    SetStatus($"Error: {e.Message}");
                    _failures++;
                    _retryAt = Clock.Now() + Math.Min(30, 1 << Math.Min(_failures, 5)) * Clock.PerSecond;
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task TickAsync(RecorderSettings settings)
    {
        var previous = _game;
        if (!settings.TestSource) _game = _detect();

        if (Idle(settings))
        {
            await StopCaptureAsync(); // frees the buffer
            UpdateStatus();
            return;
        }
        if (_video is { } video)
        {
            var newGame = previous != null && _game != null && previous.ProcessId != _game.ProcessId;
            var moved = !WindowMode(settings) && !settings.TestSource && settings.MonitorIndex < 0 && MonitorChanged(settings);
            var rewindowed = WindowMode(settings) && !Games.IsMinimized(_game!.Window)
                && (_game.Window != _window || _size.Changed(Games.ClientSize(_window)));
            // A still or minimized window sends nothing, which is not a failure.
            var dead = WindowMode(settings) ? video.Exited : video.Stalled;
            // A different game, screen or window starts a fresh buffer.
            if (newGame || moved || rewindowed || dead)
            {
                if (dead) Trace.TraceWarning($"video capture stopped: {video.Error}");
                var encoder = video.Encoder.Name;
                _video = null;
                await video.DisposeAsync();
                if (newGame)
                {
                    _audio?.Dispose();
                    _audio = null;
                }
                await StartCaptureAsync(settings, encoder);
                _failures = 0;
            }
        }
        else if (Clock.Now() >= _retryAt && !Waiting(settings))
        {
            await StartCaptureAsync(settings);
            _failures = 0;
        }
        if (_video == null) return;
        _audio?.Update(_games.IsGame);
        // Also keep the audio under video that stopped advancing (minimized window).
        var (from, to) = _video.Ring.Span ?? default;
        _audio?.Trim(PcmTimeline.FrameAt(Clock.Now() - (settings.Seconds + 10) * Clock.PerSecond),
            PcmTimeline.FrameAt(from), PcmTimeline.FrameAt(to));
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var settings = _settings;
        if (settings == null) return;
        if (_video is not { } video)
        {
            SetStatus(Idle(settings) ? "Waiting for a game"
                : Waiting(settings) ? "Waiting for the game window" : "Error: not capturing");
            return;
        }
        var status = $"Recording {(settings.TestSource ? "test source" : _game?.Name ?? "screen")} · {(video.Encoder.Av1 ? "AV1" : "H.264")} ({video.Encoder.Name})";
        if (WindowMode(settings)) status += " · game window only";
        if (!video.Encoder.Hardware && !settings.TestSource) status += " · No hardware encoder found, recording on the CPU";
        if (_audio?.Warning is { } warning) status += $" · {warning}";
        SetStatus(status);
    }
}
