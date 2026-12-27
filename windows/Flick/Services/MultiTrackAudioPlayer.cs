using Windows.Media.Audio;
using Windows.Media.Render;
using Windows.Storage;

namespace Flick.App.Services;

/// <summary>
/// Simultaneous, zero-inter-track-drift multi-track audio playback powered by a single
/// Windows <see cref="AudioGraph"/> clock. Supports true live 0–200% per-track gain boost
/// and independent mute without stopping playback.
/// </summary>
public sealed class MultiTrackAudioPlayer : IDisposable
{
    private AudioGraph? _graph;
    private AudioDeviceOutputNode? _outputNode;
    private readonly Dictionary<int, AudioFileInputNode> _trackNodes = [];
    private readonly Dictionary<int, (double VolumePercent, bool IsMuted)> _trackMix = [];
    private double _masterVolume = 1.0;
    private bool _masterMuted;
    private double _playbackRate = 1.0;
    private bool _isPlaying;

    public bool IsReady => _graph is not null && _outputNode is not null && _trackNodes.Count > 0;
    public int TrackCount => _trackNodes.Count;

    public TimeSpan Position
    {
        get
        {
            foreach (var node in _trackNodes.Values)
                return node.Position;
            return TimeSpan.Zero;
        }
    }

    public async Task<bool> InitializeAsync(IReadOnlyList<(int AudioIndex, string WavPath)> tracks, CancellationToken ct)
    {
        Dispose();
        if (tracks.Count == 0)
            return false;

        try
        {
            var settings = new AudioGraphSettings(AudioRenderCategory.Media)
            {
                QuantumSizeSelectionMode = QuantumSizeSelectionMode.LowestLatency
            };
            var graphResult = await AudioGraph.CreateAsync(settings);
            if (graphResult.Status != AudioGraphCreationStatus.Success || ct.IsCancellationRequested)
            {
                graphResult.Graph?.Dispose();
                return false;
            }

            _graph = graphResult.Graph;
            var outResult = await _graph.CreateDeviceOutputNodeAsync();
            if (outResult.Status != AudioDeviceNodeCreationStatus.Success || ct.IsCancellationRequested)
            {
                Dispose();
                return false;
            }
            _outputNode = outResult.DeviceOutputNode;

            foreach (var (audioIndex, wavPath) in tracks)
            {
                if (ct.IsCancellationRequested)
                {
                    Dispose();
                    return false;
                }
                if (!File.Exists(wavPath))
                    continue;

                var file = await StorageFile.GetFileFromPathAsync(wavPath);
                var inputResult = await _graph.CreateFileInputNodeAsync(file);
                if (inputResult.Status != AudioFileNodeCreationStatus.Success)
                    continue;

                var node = inputResult.FileInputNode;
                node.PlaybackSpeedFactor = _playbackRate;
                node.AddOutgoingConnection(_outputNode);
                node.Stop();
                _trackNodes[audioIndex] = node;
                if (!_trackMix.ContainsKey(audioIndex))
                    _trackMix[audioIndex] = (100.0, false);
                ApplyTrackGain(audioIndex);
            }

            if (_trackNodes.Count == 0)
            {
                Dispose();
                return false;
            }

            _graph.Start();
            return true;
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    public void Play()
    {
        if (!IsReady) return;
        _isPlaying = true;
        foreach (var node in _trackNodes.Values)
            node.Start();
    }

    public void Pause()
    {
        if (!IsReady) return;
        _isPlaying = false;
        foreach (var node in _trackNodes.Values)
            node.Stop();
    }

    public void Seek(TimeSpan position)
    {
        if (!IsReady) return;
        foreach (var node in _trackNodes.Values)
        {
            var dur = node.Duration;
            var target = position < TimeSpan.Zero ? TimeSpan.Zero : (dur > TimeSpan.Zero && position > dur ? dur : position);
            node.Seek(target);
        }
    }

    /// <summary>
    /// Resyncs all audio tracks if drift relative to video clock exceeds threshold.
    /// Returns true if a resync seek was applied.
    /// </summary>
    public bool SyncToVideoClock(TimeSpan videoPosition, double maxDriftMs = 80.0)
    {
        if (!IsReady || !_isPlaying)
            return false;
        double drift = Math.Abs((Position - videoPosition).TotalMilliseconds);
        if (drift > maxDriftMs)
        {
            Seek(videoPosition);
            return true;
        }
        return false;
    }

    public void SetMasterVolume(double volume01, bool muted)
    {
        _masterVolume = Math.Clamp(volume01, 0.0, 1.0);
        _masterMuted = muted;
        foreach (var index in _trackNodes.Keys)
            ApplyTrackGain(index);
    }

    public void SetTrackMix(int audioIndex, double volumePercent, bool isMuted)
    {
        _trackMix[audioIndex] = (Math.Clamp(volumePercent, 0.0, 200.0), isMuted);
        ApplyTrackGain(audioIndex);
    }

    public void SetPlaybackRate(double rate)
    {
        _playbackRate = Math.Clamp(rate, 0.25, 4.0);
        foreach (var node in _trackNodes.Values)
            node.PlaybackSpeedFactor = _playbackRate;
    }

    private void ApplyTrackGain(int audioIndex)
    {
        if (!_trackNodes.TryGetValue(audioIndex, out var node))
            return;
        var (volPct, muted) = _trackMix.TryGetValue(audioIndex, out var m) ? m : (100.0, false);
        node.OutgoingGain = (_masterMuted || muted) ? 0.0 : _masterVolume * (volPct / 100.0);
    }

    public void Dispose()
    {
        try { _graph?.Stop(); } catch { }
        foreach (var node in _trackNodes.Values)
        {
            try { node.Dispose(); } catch { }
        }
        _trackNodes.Clear();
        try { _outputNode?.Dispose(); } catch { }
        _outputNode = null;
        try { _graph?.Dispose(); } catch { }
        _graph = null;
        _isPlaying = false;
    }
}
