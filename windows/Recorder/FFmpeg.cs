using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flick;

internal static class FFmpeg
{
    private static readonly KillOnExitJob Job = new();

    public static string Find(string name = "ffmpeg.exe")
    {
        var folders = new[] { AppContext.BaseDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        foreach (var folder in folders)
        {
            if (folder.Length == 0) continue;
            var path = Path.Combine(folder.Trim('"'), name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"{name} was not found next to the application or on PATH");
    }

    public static Process Start(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(Find())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start");
        Job.Add(process);
        return process;
    }

    /// <summary>Drains stderr, keeping the last few lines for error messages.</summary>
    public static async Task<string> TailAsync(StreamReader reader)
    {
        var lines = new Queue<string>();
        while (await reader.ReadLineAsync() is { } line)
        {
            lines.Enqueue(line);
            if (lines.Count > 8) lines.Dequeue();
        }
        return string.Join(" | ", lines);
    }

    /// <summary>A job object so FFmpeg never outlives a crashed or killed recorder.</summary>
    private sealed class KillOnExitJob
    {
        private readonly IntPtr _job;

        public KillOnExitJob()
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            var limits = new ExtendedLimits { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ };
            SetInformationJobObject(_job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>());
        }

        public void Add(Process process)
        {
            try { AssignProcessToJobObject(_job, process.Handle); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        }

        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on x64; only LimitFlags is used.
        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct ExtendedLimits
        {
            [FieldOffset(16)] public uint LimitFlags;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits info, int size);
        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
