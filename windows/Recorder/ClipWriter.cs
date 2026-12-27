using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Flick;

internal static class ClipWriter
{
    /// <summary>
    /// Muxes a snapshot into an MP4: video is stream-copied, the PCM tracks are
    /// cut to the same stretch of the clock and encoded to AAC.
    /// </summary>
    public static async Task<string> WriteAsync(VideoSnapshot video, IReadOnlyList<PcmTimeline> tracks, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".flick-{Guid.NewGuid():N}.part");
        var start = PcmTimeline.FrameAt(video.Start);
        var frames = (int)PcmTimeline.FrameAt(video.Duration);
        var audio = tracks.Select(t => (t.Title, Pcm: t.Read(start, frames), Pipe: $"flick-{Guid.NewGuid():N}")).ToArray();
        var pipes = audio.Select(a => new NamedPipeServerStream(a.Pipe, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 1 << 16)).ToArray();

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-y", "-f", "mp4", "-i", "pipe:0" };
        foreach (var a in audio)
            args.AddRange(["-f", "s16le", "-ar", $"{PcmTimeline.Rate}", "-ch_layout", "stereo", "-i", $@"\\.\pipe\{a.Pipe}"]);
        args.AddRange(["-map", "0:v"]);
        for (var i = 0; i < audio.Length; i++)
        {
            args.AddRange(["-map", $"{i + 1}:a",
                $"-metadata:s:a:{i}", $"title={audio[i].Title}",
                $"-metadata:s:a:{i}", $"handler_name={audio[i].Title}"]);
        }
        args.AddRange(["-c:v", "copy", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", "-f", "mp4", temp]);

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var succeeded = false;
        try
        {
            using var process = FFmpeg.Start(args);
            try
            {
                var errors = FFmpeg.TailAsync(process.StandardError);
                var output = process.StandardOutput.ReadToEndAsync();
                var feeds = new List<Task>
                {
                    Feed(async token =>
                    {
                        var stdin = process.StandardInput.BaseStream;
                        await stdin.WriteAsync(video.Init, token);
                        foreach (var frame in video.Frames) await stdin.WriteAsync(frame.Data, token);
                        process.StandardInput.Close();
                    }, cancel.Token),
                };
                for (var i = 0; i < audio.Length; i++)
                {
                    var (pipe, pcm) = (pipes[i], audio[i].Pcm);
                    feeds.Add(Feed(async token =>
                    {
                        await pipe.WaitForConnectionAsync(token);
                        var bytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
                        await pipe.WriteAsync(bytes, token);
                        await pipe.DisposeAsync(); // end of stream for FFmpeg
                    }, cancel.Token));
                }

                await process.WaitForExitAsync(cancel.Token);
                var code = process.ExitCode;
                cancel.Cancel(); // release feeds FFmpeg never read
                await Task.WhenAll(feeds);
                await output;
                if (code != 0) throw new IOException($"Couldn't save clip: {await errors}");
            }
            finally
            {
                try
                {
                    if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            }
            var path = ClipNames.Publish(temp, folder, name);
            succeeded = true;
            return path;
        }
        finally
        {
            foreach (var pipe in pipes) await pipe.DisposeAsync();
            if (!succeeded) File.Delete(temp);
        }
    }

    // A broken pipe just means FFmpeg stopped reading; its exit code reports why.
    private static async Task Feed(Func<CancellationToken, Task> write, CancellationToken token)
    {
        try { await write(token); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}
