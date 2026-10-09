using System.Runtime.InteropServices;

namespace AudioMixer.Helper;

/// <summary>One audio endpoint as the helper sees it (read fresh for every request).</summary>
/// <param name="Id">MMDevice endpoint id.</param>
/// <param name="DeviceDescription">PKEY_Device_DeviceDesc {a45c254e-df1c-4efd-8020-67d146a850e0},2, e.g. "Line 1".</param>
/// <param name="DevicePath">{233164c8-1b2c-4c7d-bc68-b671687a2567},1, the KS filter interface path (contains the driver GUID).</param>
/// <param name="IsRender">True for playback endpoints.</param>
public sealed record HelperEndpoint(string Id, string? DeviceDescription, string? DevicePath, bool IsRender);

/// <summary>Enumerates endpoints (read-only).</summary>
public interface IEndpointStore
{
    HelperEndpoint? Find(string endpointId);
}

/// <summary>
/// Writes the device description, which is the name Windows shows as "&lt;DeviceDesc&gt; (&lt;interface name&gt;)".
///
/// Methods considered (see README "Windows device names"):
/// 1. <b>IPropertyStore</b> (implemented, <see cref="PropertyStoreNameWriter"/>): IMMDevice::OpenPropertyStore(STGM_READWRITE),
///    SetValue(PKEY_Device_DeviceDesc), Commit. The documented MMDevice API. The write goes through the AudioEndpointBuilder
///    service, which updates the MMDevices registry key and raises IMMNotificationClient::OnPropertyValueChanged, so Sound
///    settings, Discord and OBS pick the name up without a restart (unverified on this machine). Needs Administrator or
///    LocalSystem: a standard or non-elevated caller gets E_ACCESSDENIED.
/// 2. <b>IPolicyConfig::SetPropertyValue</b> (not implemented): undocumented COM interface that mmsys.cpl uses. Same
///    backend and same privilege need as (1), but its IID changes between Windows builds, so it is fragile.
/// 3. <b>Registry</b> (not implemented): HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{Render|Capture}\{guid}\Properties,
///    value "{a45c254e-df1c-4efd-8020-67d146a850e0},2". Key owner is SYSTEM; Administrators have SetValue (SYSTEM has no
///    explicit ACE but, as owner, could grant itself one). No change notification: AudioEndpointBuilder keeps its cached
///    copy until it restarts, and may write the old value back. Worst option.
/// </summary>
public interface IEndpointNameWriter
{
    /// <summary>Short id of the method, reported to clients (e.g. "propertyStore").</summary>
    string Method { get; }

    void SetDeviceDescription(string endpointId, string name);
}

/// <summary>COM interop for the MMDevice API: endpoint lookup (read) and the IPropertyStore name write.</summary>
public sealed class MmEndpointStore : IEndpointStore
{
    public HelperEndpoint? Find(string endpointId)
    {
        var enumerator = MmInterop.CreateEnumerator();
        try
        {
            if (enumerator.GetDevice(endpointId, out var device) != 0 || device is null) return null;
            try
            {
                if (device.OpenPropertyStore(MmInterop.STGM_READ, out var store) != 0 || store is null) return null;
                try
                {
                    var desc = MmInterop.ReadString(store, MmInterop.PKEY_Device_DeviceDesc);
                    var path = MmInterop.ReadString(store, MmInterop.PKEY_Endpoint_DevicePath);
                    var isRender = device is MmInterop.IMMEndpoint ep && ep.GetDataFlow(out var flow) == 0 ? flow == 0
                        : endpointId.StartsWith("{0.0.0.", StringComparison.Ordinal);
                    return new HelperEndpoint(endpointId, desc, path, isRender);
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }
}

public sealed class PropertyStoreNameWriter : IEndpointNameWriter
{
    public string Method => "propertyStore";

    public void SetDeviceDescription(string endpointId, string name)
    {
        var enumerator = MmInterop.CreateEnumerator();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDevice(endpointId, out var device));
            try
            {
                Marshal.ThrowExceptionForHR(device.OpenPropertyStore(MmInterop.STGM_READWRITE, out var store));
                try
                {
                    var key = MmInterop.PKEY_Device_DeviceDesc;
                    var pv = MmInterop.PropVariant.FromString(name);
                    try
                    {
                        Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref pv));
                        Marshal.ThrowExceptionForHR(store.Commit());
                    }
                    finally { pv.Clear(); }
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }
}

internal static class MmInterop
{
    public const uint STGM_READ = 0;
    public const uint STGM_READWRITE = 2;

    public static readonly PROPERTYKEY PKEY_Device_DeviceDesc = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    public static readonly PROPERTYKEY PKEY_Endpoint_DevicePath = new(new Guid("233164c8-1b2c-4c7d-bc68-b671687a2567"), 1);

    public static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

    public static string? ReadString(IPropertyStore store, PROPERTYKEY key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try { return pv.AsString(); }
        finally { pv.Clear(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct PROPERTYKEY(Guid fmtid, uint pid)
    {
        public readonly Guid FmtId = fmtid;
        public readonly uint Pid = pid;
    }

    /// <summary>PROPVARIANT (24 bytes on x64). Only VT_LPWSTR is read or written here.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct PropVariant
    {
        private const ushort VT_LPWSTR = 31;

        [FieldOffset(0)] private ushort _vt;
        [FieldOffset(8)] private IntPtr _ptr;

        public static PropVariant FromString(string s) => new() { _vt = VT_LPWSTR, _ptr = Marshal.StringToCoTaskMemUni(s) };

        public readonly string? AsString() => _vt == VT_LPWSTR && _ptr != IntPtr.Zero ? Marshal.PtrToStringUni(_ptr) : null;

        public void Clear() => PropVariantClear(ref this);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, out IntPtr iface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMEndpoint
    {
        [PreserveSig] int GetDataFlow(out int dataFlow);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PropVariant value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
}
