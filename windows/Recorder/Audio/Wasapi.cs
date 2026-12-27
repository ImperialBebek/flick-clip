using System.Runtime.InteropServices;

namespace Flick;

/// <summary>The slice of Core Audio the recorder needs.</summary>
internal static class Wasapi
{
    public const int Render = 0, Capture = 1;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class EnumeratorClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid Format;
        public int Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(8)] public int BlobSize;
        [FieldOffset(16)] public IntPtr BlobData;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long duration, long period, in WaveFormat format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long period, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long time);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort Tag, Channels;
        public int Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;

        public static WaveFormat Pcm => new()
        {
            Tag = 1,
            Channels = PcmTimeline.Channels,
            Rate = PcmTimeline.Rate,
            BytesPerSecond = PcmTimeline.Rate * PcmTimeline.Channels * 2,
            BlockAlign = PcmTimeline.Channels * 2,
            Bits = 16,
        };
    }

    public static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new EnumeratorClass();

    /// <summary>The system default endpoint's ID, or null when there is none.</summary>
    public static string? DefaultId(int flow)
    {
        var enumerator = Enumerator();
        var found = enumerator.GetDefaultAudioEndpoint(flow, 0, out var device) == 0;
        Marshal.ReleaseComObject(enumerator);
        if (!found) return null;
        var result = device.GetId(out var id) == 0 ? id : null;
        Marshal.ReleaseComObject(device);
        return result;
    }

    public static IEnumerable<IMMDevice> Devices(int flow)
    {
        if (Enumerator().EnumAudioEndpoints(flow, 1 /* active */, out var devices) != 0) yield break;
        devices.GetCount(out var count);
        for (var i = 0; i < count; i++)
            if (devices.Item(i, out var device) == 0) yield return device;
    }

    public static string Name(IMMDevice device)
    {
        if (device.OpenPropertyStore(0, out var store) != 0) return "";
        var key = new PropertyKey { Format = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        if (store.GetValue(key, out var value) != 0 || value.Type != 31 /* LPWSTR */) return "";
        var name = Marshal.PtrToStringUni(value.Pointer) ?? "";
        Marshal.FreeCoTaskMem(value.Pointer);
        return name;
    }

    public static IAudioClient Client(IMMDevice device)
    {
        Marshal.ThrowExceptionForHR(device.Activate(typeof(IAudioClient).GUID, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var client));
        return (IAudioClient)client;
    }

    // ---- Process loopback (Windows 10 2004 and later) ----

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAgileObject { }

    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly TaskCompletionSource<IActivateAudioInterfaceAsyncOperation> Done = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Done.TrySetResult(operation);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParameters
    {
        public int Type;
        public uint ProcessId;
        public int Mode;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, in Guid iid,
        in PropVariant parameters, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation operation);

    /// <summary>A loopback client that hears only this process and its children.</summary>
    public static IAudioClient ProcessClient(uint processId)
    {
        var size = Marshal.SizeOf<ActivationParameters>();
        var blob = Marshal.AllocCoTaskMem(size);
        try
        {
            Marshal.StructureToPtr(new ActivationParameters { Type = 1, ProcessId = processId, Mode = 0 }, blob, false);
            var parameters = new PropVariant { Type = 65 /* VT_BLOB */, BlobSize = size, BlobData = blob };
            var completion = new Completion();
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", typeof(IAudioClient).GUID,
                parameters, completion, out _));
            if (!completion.Done.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("process audio activation timed out");
            Marshal.ThrowExceptionForHR(completion.Done.Task.Result.GetActivateResult(out var result, out var client));
            Marshal.ThrowExceptionForHR(result);
            return (IAudioClient)client;
        }
        finally
        {
            Marshal.FreeCoTaskMem(blob);
        }
    }

    // ---- Sessions: which processes are playing audio ----

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr session, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr session, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(IntPtr group, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
    }

    public static HashSet<uint> SessionProcesses()
    {
        var result = new HashSet<uint>();
        foreach (var device in Devices(Render))
        {
            if (device.Activate(typeof(IAudioSessionManager2).GUID, 23, IntPtr.Zero, out var manager) != 0) continue;
            if (((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions) == 0)
            {
                sessions.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var session) != 0) continue;
                    if (session is IAudioSessionControl2 control && control.IsSystemSoundsSession() != 0
                        && control.GetProcessId(out var id) >= 0 && id != 0) result.Add(id);
                    Marshal.ReleaseComObject(session);
                }
                Marshal.ReleaseComObject(sessions);
            }
            Marshal.ReleaseComObject(manager);
            Marshal.ReleaseComObject(device);
        }
        return result;
    }
}
