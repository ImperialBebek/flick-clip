using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Flick;

/// <summary>One encoder to try. Unscaled is the last resort for a GPU whose scaler refuses the frames.</summary>
internal sealed record Encoder(string Name, bool Scale = true)
{
    public bool Av1 => Name.StartsWith("av1_", StringComparison.Ordinal);
    public bool Hardware => Name != "libx264";
    public string Vendor => Name[(Name.IndexOf('_') + 1)..];
}

/// <summary>One FFmpeg capture-and-encode process feeding a <see cref="VideoRing"/>.</summary>
internal sealed class VideoCapture : IAsyncDisposable
{
    private readonly Process _process;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _reader = Task.CompletedTask;
    private Task<string> _errors = Task.FromResult("");

    private VideoCapture(Process process, Encoder encoder, VideoRing ring)
    {
        _process = process;
        Encoder = encoder;
        Ring = ring;
    }

    public Encoder Encoder { get; }
    public VideoRing Ring { get; }
    private long _lastFrame;

    public bool Exited => _reader.IsCompleted;
    /// <summary>Exited, or alive but no longer delivering frames.</summary>
    public bool Stalled => Exited || Clock.Now() - Volatile.Read(ref _lastFrame) > 5 * Clock.PerSecond;
    public string Error => _errors.IsCompletedSuccessfully ? _errors.Result : "";

    public static IReadOnlyList<Encoder> Candidates(RecorderSettings settings)
    {
        string[] vendors = ["amf", "nvenc", "qsv"];
        if (settings.Encoder != "auto")
        {
            var vendor = settings.Encoder[(settings.Encoder.LastIndexOf('_') + 1)..];
            if (!vendors.Contains(vendor)) throw new ArgumentException($"unknown encoder '{settings.Encoder}'");
            vendors = [vendor];
        }
        if (settings.Codec is not ("auto" or "av1" or "h264")) throw new ArgumentException($"unknown codec '{settings.Codec}'");

        var list = new List<Encoder>();
        if (settings.Codec != "h264") list.AddRange(vendors.Select(v => new Encoder($"av1_{v}")));
        // AV1 is a preference, not a promise: H.264 is always the fallback.
        list.AddRange(vendors.Select(v => new Encoder($"h264_{v}")));
        if (settings.MaxHeight > 0) list.AddRange(vendors.Where(v => v == "nvenc").Select(v => new Encoder($"h264_{v}", false)));
        if (settings.Encoder == "auto") list.Add(new Encoder("libx264"));
        return list;
    }

    public static List<string> Arguments(RecorderSettings settings, Encoder encoder, int output, IntPtr window = default, IntPtr monitor = default)
    {
        var fps = settings.Fps.ToString(CultureInfo.InvariantCulture);
        var height = settings.MaxHeight > 0 ? $"'min(ih,{settings.MaxHeight})'" : "ih";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats" };
        string filter;
        if (settings.TestSource)
        {
            args.AddRange(["-re", "-f", "lavfi", "-i", $"testsrc2=size=1920x1080:rate={fps}"]);
            filter = $"scale=-2:{height},format=nv12";
        }
        else
        {
            if (settings.GameWindow && window == IntPtr.Zero) throw new InvalidOperationException("there is no game window to record");
            var source = settings.GameWindow
                // The canvas keeps the window's starting size; a resize is scaled into it.
                ? $"gfxcapture=hwnd={(ulong)window}:max_framerate={fps}:capture_cursor=1:width=-2:height=-2:resize_mode=scale_aspect"
                : monitor != IntPtr.Zero
                ? $"gfxcapture=hmonitor={(ulong)monitor}:max_framerate={fps}:capture_cursor=1"
                : $"ddagrab=output_idx={output}:framerate={fps}";
            args.AddRange(["-f", "lavfi", "-i", source]);
            filter = encoder.Vendor switch
            {
                "amf" => $"vpp_amf=w=-2:h={height}:format=nv12:color_profile=bt709:out_color_range=studio",
                "nvenc" => encoder.Scale && settings.MaxHeight > 0 ? $"scale_d3d11=width=-2:height={height}:format=nv12" : "",
                "qsv" => $"hwmap=derive_device=qsv,format=qsv,vpp_qsv=w=-2:h={height}:format=nv12",
                _ => $"hwdownload,format=bgra,scale=-2:{height}:out_color_matrix=bt709:out_range=tv,format=yuv420p",
            };
        }
        if (filter.Length > 0) args.AddRange(["-vf", filter]);
        // A window only delivers frames when it draws, so keep their real times
        // instead of encoding a burst of duplicates after a pause.
        if (settings.GameWindow && !settings.TestSource) args.AddRange(["-fps_mode", "vfr", "-enc_time_base", "1/90000"]);
        else args.AddRange(["-fps_mode", "cfr", "-r", fps]);
        args.AddRange(["-c:v", encoder.Name]);

        switch (encoder.Vendor)
        {
            case "amf":
                args.AddRange(["-usage", "lowlatency", "-quality", "speed", "-rc", "vbr_peak", "-async_depth", "1", "-forced_idr", "1"]);
                if (!encoder.Av1) args.AddRange(["-bf", "0"]);
                break;
            case "nvenc":
                args.AddRange(["-preset", "p2", "-rc", "vbr", "-bf", "0", "-delay", "0", "-forced-idr", "1"]);
                break;
            case "qsv":
                args.AddRange(["-preset", "veryfast", "-bf", "0", "-async_depth", "1", "-forced_idr", "1"]);
                break;
            default:
                args.AddRange(["-preset", "veryfast", "-tune", "zerolatency"]);
                break;
        }

        // AV1 matches H.264 quality at about 60% of the bitrate.
        var kbps = settings.BitrateMbps * (encoder.Av1 ? 600 : 1000);
        args.AddRange([
            "-b:v", $"{kbps}k", "-maxrate", $"{kbps * 3 / 2}k", "-bufsize", $"{kbps * 2}k",
            "-g", fps, "-force_key_frames", "expr:gte(t,n_forced)",
            "-movflags", "+empty_moov+default_base_moof+frag_every_frame",
            "-flush_packets", "1", "-f", "mp4", "pipe:1",
        ]);
        return args;
    }

    /// <summary>Starts the encoders in order until one produces video.</summary>
    public static async Task<VideoCapture> StartAsync(RecorderSettings settings, int output, Func<VideoRing> newRing, string? preferred = null, IntPtr window = default)
    {
        var candidates = Candidates(settings).OrderByDescending(e => e.Name == preferred).ToList();
        var failures = new List<string>();
        // Resolve the DXGI output to a handle rather than assuming the
        // graphics capture API enumerates monitors in the same order.
        var monitor = IntPtr.Zero;
        if (!settings.TestSource && !settings.GameWindow)
        {
            var outputs = Monitors.List();
            if ((uint)output >= outputs.Count) throw new InvalidOperationException("Selected display is unavailable.");
            monitor = outputs[output].Handle;
        }
        foreach (var encoder in candidates)
        foreach (var handle in monitor == IntPtr.Zero ? new[] { IntPtr.Zero } : new[] { monitor, IntPtr.Zero })
        {
            var capture = new VideoCapture(FFmpeg.Start(Arguments(settings, encoder, output, window, handle)), encoder, newRing());
            try
            {
                capture.Run();
                var first = await Task.WhenAny(capture._ready.Task, capture._reader, Task.Delay(TimeSpan.FromSeconds(8)));
                if (first == capture._ready.Task) return capture;
                await capture.DisposeAsync();
                failures.Add($"{encoder.Name}: {(capture.Error.Length > 0 ? capture.Error : "no video")}");
            }
            catch
            {
                await capture.DisposeAsync();
                throw;
            }
        }
        throw new InvalidOperationException("Video capture could not start. " + string.Join("; ", failures));
    }

    private void Run()
    {
        _errors = FFmpeg.TailAsync(_process.StandardError);
        _reader = Task.Run(async () =>
        {
            try
            {
                await Fmp4.ReadAsync(_process.StandardOutput.BaseStream, Ring.SetInit, frame =>
                {
                    var now = Clock.Now();
                    Volatile.Write(ref _lastFrame, now);
                    Ring.Add(frame, now);
                    _ready.TrySetResult();
                }, _cancel.Token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                Trace.TraceWarning($"video stream ended: {e.Message}");
            }
            await _errors;
        });
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(true);
            // Kill only asks; don't report stopped while the encoder still holds the GPU.
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or TimeoutException) { }
        _cancel.Cancel();
        await _reader;
        await _errors;
        _process.Dispose();
        _cancel.Dispose();
    }
}
