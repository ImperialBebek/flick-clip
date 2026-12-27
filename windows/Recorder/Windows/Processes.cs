using System.Runtime.InteropServices;
using System.Text;

namespace Flick;

/// <summary>A running process: parent and executable name without ".exe".</summary>
internal sealed record ProcessEntry(uint Parent, string Name);

internal static class Processes
{
    public static Dictionary<uint, ProcessEntry> Snapshot()
    {
        var result = new Dictionary<uint, ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(2 /* processes */, 0);
        if (snapshot == new IntPtr(-1)) return result;
        try
        {
            var entry = new Entry { Size = Marshal.SizeOf<Entry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                result[entry.ProcessId] = new(entry.ParentId, Path.GetFileNameWithoutExtension(entry.ExeFile));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }

    /// <summary>The executable path; works for anti-cheat protected games too.</summary>
    public static string? PathOf(uint processId)
    {
        var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            var length = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref length) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public int Size, Usage;
        public uint ProcessId;
        public IntPtr HeapId;
        public int ModuleId, Threads;
        public uint ParentId;
        public int Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(int flags, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
