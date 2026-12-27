using System.Diagnostics;

namespace Flick;

internal enum AppCategory { Game, Voice, Other }

/// <summary>Owns the audio tracks and keeps their captures matched to devices and running apps.</summary>
internal sealed class AudioMixer : IDisposable
{
    private static readonly HashSet<string> VoiceApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "discordcanary", "discordptb", "vesktop", "webcord", "legcord", "armcord",
        "teamspeak", "teamspeak3", "ts3client_win64", "ts3client_win32", "mumble", "zoom",
    };

    private readonly RecorderSettings _settings;
    private readonly PcmTimeline? _system, _game, _voice, _other, _mic;
    private readonly Dictionary<uint, (AudioCapture Capture, AppCategory Category)> _apps = new();
    private (string Id, AudioCapture Capture)? _systemCapture, _micCapture;
    private Timer? _tone;

    public AudioMixer(RecorderSettings settings)
    {
        _settings = settings;
        var tracks = new List<PcmTimeline>();
        PcmTimeline Track(string title)
        {
            var track = new PcmTimeline(title);
            tracks.Add(track);
            return track;
        }
        if (settings.SystemAudio && !settings.PerAppAudio) _system = Track("System");
        if (settings.SystemAudio && settings.PerAppAudio)
        {
            if (settings.TrackGame) _game = Track("Game");
            if (settings.TrackVoice) _voice = Track("Voice");
            if (settings.TrackOther) _other = Track("Other");
        }
        if (settings.Microphone) _mic = Track("Mic");
        Tracks = tracks;
        if (settings.TestSource) StartTones();
    }

    public IReadOnlyList<PcmTimeline> Tracks { get; }

    /// <summary>What isn't being recorded as asked, for the status line.</summary>
    public string? Warning { get; private set; }

    public static AppCategory? Classify(uint processId, string name, bool isGame, uint ownProcessId)
    {
        if (processId == ownProcessId || name.Equals("flick", StringComparison.OrdinalIgnoreCase)) return null;
        if (isGame) return AppCategory.Game;
        return VoiceApps.Contains(name) ? AppCategory.Voice : AppCategory.Other;
    }

    /// <summary>
    /// The top of the same-named process family (browsers and Discord play from
    /// helper processes), so each app is captured once.
    /// </summary>
    public static uint Root(uint processId, IReadOnlyDictionary<uint, ProcessEntry> processes)
    {
        var seen = new HashSet<uint>();
        while (seen.Add(processId)
            && processes.TryGetValue(processId, out var process)
            && processes.TryGetValue(process.Parent, out var parent)
            && parent.Name.Equals(process.Name, StringComparison.OrdinalIgnoreCase))
            processId = process.Parent;
        return processId;
    }

    internal static IEnumerable<uint> Ancestors(uint processId, IReadOnlyDictionary<uint, ProcessEntry> processes)
    {
        var seen = new HashSet<uint> { processId };
        while (processes.TryGetValue(processId, out var process) && seen.Add(process.Parent))
        {
            processId = process.Parent;
            yield return processId;
        }
    }

    /// <summary>Follows default devices, unplugged microphones and apps that start or stop playing.</summary>
    public void Update(Func<uint, bool> isGame)
    {
        if (_settings.TestSource) return;
        var warnings = new List<string>();
        if (_system != null)
        {
            var id = Wasapi.DefaultId(Wasapi.Render);
            _systemCapture = Follow(_systemCapture, id, () => AudioCapture.System(id!, _system), warnings, "system audio");
        }
        if (_mic != null)
        {
            var id = MicrophoneId(warnings);
            _micCapture = Follow(_micCapture, id, () => AudioCapture.Microphone(id!, _mic), warnings, "microphone");
        }
        if (_game != null || _voice != null || _other != null) UpdateApps(isGame, warnings);
        Warning = warnings.Count > 0 ? string.Join("; ", warnings) : null;
    }

    private string? MicrophoneId(List<string> warnings)
    {
        var wanted = _settings.MicDevice;
        if (wanted.Length > 0 && wanted != "default")
        {
            if (Wasapi.Devices(Wasapi.Capture).Any(d => d.GetId(out var id) == 0 && id == wanted)) return wanted;
            warnings.Add("chosen microphone is missing, using the default");
        }
        return Wasapi.DefaultId(Wasapi.Capture);
    }

    private static (string, AudioCapture)? Follow((string Id, AudioCapture Capture)? current, string? id,
        Func<AudioCapture> open, List<string> warnings, string what)
    {
        if (current is { } c && c.Id == id && c.Capture.Alive) return current;
        current?.Capture.Dispose();
        if (id == null)
        {
            warnings.Add($"no {what} device");
            return null;
        }
        try
        {
            return (id, open());
        }
        catch (InvalidOperationException e)
        {
            warnings.Add(e.Message);
            return null;
        }
    }

    // WASAPI loopback includes the entire process tree. Exclude launchers
    // spanning categories before collapsing same-category descendants.
    internal static void SelectRoots(Dictionary<uint, AppCategory> wanted,
        IReadOnlyDictionary<uint, ProcessEntry> processes)
    {
        var excluded = new HashSet<uint>();
        foreach (var (id, category) in wanted)
            foreach (var ancestor in Ancestors(id, processes))
                if (wanted.TryGetValue(ancestor, out var parent) && parent != category)
                    excluded.Add(ancestor);
        foreach (var id in excluded) wanted.Remove(id);
        foreach (var id in wanted.Keys.ToArray())
            if (Ancestors(id, processes).Any(wanted.ContainsKey)) wanted.Remove(id);
    }

    private void UpdateApps(Func<uint, bool> isGame, List<string> warnings)
    {
        var processes = Processes.Snapshot();
        var wanted = new Dictionary<uint, AppCategory>();
        var own = (uint)Environment.ProcessId;
        foreach (var id in Wasapi.SessionProcesses())
        {
            if (!processes.TryGetValue(id, out var process)) continue;
            var root = Root(id, processes);
            if (Classify(root, process.Name, isGame(id) || isGame(root), own) is { } category) wanted[root] = category;
        }
        // Include quiet captures in the same decision. Otherwise a launcher
        // opened before the game would keep recording the game into Other.
        foreach (var (id, app) in _apps)
            if (processes.ContainsKey(id) && app.Capture.Alive)
                wanted.TryAdd(id, app.Category);
        SelectRoots(wanted, processes);
        foreach (var (id, app) in _apps.ToArray())
        {
            if (app.Capture.Alive && wanted.TryGetValue(id, out var category) && category == app.Category) continue;
            app.Capture.Dispose();
            _apps.Remove(id);
        }
        foreach (var (id, category) in wanted)
        {
            var track = category switch { AppCategory.Game => _game, AppCategory.Voice => _voice, _ => _other };
            if (track == null || _apps.ContainsKey(id)) continue;
            try
            {
                _apps[id] = (AudioCapture.Process(id, track), category);
            }
            catch (InvalidOperationException e)
            {
                Trace.TraceWarning(e.Message);
                warnings.Add(e.Message);
            }
        }
    }

    private void StartTones()
    {
        var placers = Tracks.Select(_ => new PacketPlacer()).ToArray();
        var last = Clock.Now();
        var samples = 0L;
        _tone = new Timer(_ =>
        {
            lock (placers)
            {
                var frames = (int)PcmTimeline.FrameAt(Clock.Now() - last);
                if (frames <= 0) return;
                var time = last;
                last += frames * Clock.PerSecond / PcmTimeline.Rate;
                for (var t = 0; t < Tracks.Count; t++)
                {
                    var block = new short[frames * PcmTimeline.Channels];
                    var hz = 440 * (t + 1);
                    for (var i = 0; i < frames; i++)
                        block[i * 2] = block[i * 2 + 1] = (short)(3000 * Math.Sin(2 * Math.PI * hz * (samples + i) / PcmTimeline.Rate));
                    Tracks[t].Write(placers[t].Place(time, frames), block);
                }
                samples += frames;
            }
        }, null, 0, 20);
    }

    public void Trim(long before, long keepFrom = 0, long keepTo = 0)
    {
        foreach (var track in Tracks) track.TrimBefore(before, keepFrom, keepTo);
    }

    public void Dispose()
    {
        if (_tone != null)
        {
            using var done = new ManualResetEvent(false);
            if (_tone.Dispose(done)) done.WaitOne();
        }
        _systemCapture?.Capture.Dispose();
        _micCapture?.Capture.Dispose();
        foreach (var app in _apps.Values) app.Capture.Dispose();
        _apps.Clear();
    }
}
