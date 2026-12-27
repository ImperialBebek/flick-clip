using System.Runtime.InteropServices;

namespace Flick;

/// <summary>
/// Outputs of the primary GPU, in the order ddagrab's <c>output_idx</c> counts them.
/// </summary>
internal static class Monitors
{
    public static List<(IntPtr Handle, string Name, int Width, int Height, bool Primary)> List()
    {
        var result = new List<(IntPtr, string, int, int, bool)>();
        var iid = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(iid, out var factory) != 0) return result;
        if (factory.EnumAdapters(0, out var adapter) == 0)
        {
            for (var i = 0; adapter.EnumOutputs(i, out var output) == 0; i++)
            {
                if (output.GetDesc(out var desc) == 0)
                {
                    var r = desc.Coordinates;
                    result.Add((desc.Monitor, desc.DeviceName, r.Right - r.Left, r.Bottom - r.Top, r.Left == 0 && r.Top == 0));
                }
                Marshal.ReleaseComObject(output);
            }
            Marshal.ReleaseComObject(adapter);
        }
        Marshal.ReleaseComObject(factory);
        return result;
    }

    public static IntPtr HandleOf(IntPtr window) => MonitorFromWindow(window, 2 /* nearest */);

    /// <summary>The output index showing a window, or null if it is on another GPU.</summary>
    public static int? IndexOf(IntPtr window)
    {
        var monitor = HandleOf(window);
        var index = List().FindIndex(m => m.Handle == monitor);
        return index < 0 ? null : index;
    }

    public static int PrimaryIndex() => Math.Max(0, List().FindIndex(m => m.Primary));

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public Rect Coordinates;
        public int Attached, Rotation;
        public IntPtr Monitor;
    }

    // Only the leading vtable slots up to the method used are declared.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int EnumAdapters(int index, out IDXGIAdapter adapter);
    }

    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int EnumOutputs(int index, out IDXGIOutput output);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int GetDesc(out OutputDescription description);
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(in Guid iid, out IDXGIFactory1 factory);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
}
