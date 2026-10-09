using System.Runtime.InteropServices;

namespace AudioMixer.Engine.Routing;

public enum AudioFlow
{
    Render = 0,  // eRender
    Capture = 1, // eCapture
}

public enum AudioRole
{
    Console = 0,        // eConsole
    Multimedia = 1,     // eMultimedia
    Communications = 2, // eCommunications
}

/// <summary>
/// Per-process default endpoint ("App volume and device preferences"). Abstracted so routing logic is testable
/// without touching the real, persistent Windows setting.
/// </summary>
public interface IAudioPolicyConfig
{
    /// <summary>deviceInterfaceId is the full \\?\SWD#MMDEVAPI#... form, or null to reset to the system default.</summary>
    void SetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role, string? deviceInterfaceId);

    /// <summary>Returns the full device interface ID, or null/empty if the process follows the default.</summary>
    string? GetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role);

    void ClearAllPersistedApplicationDefaultEndpoints();
}

/// <summary>Converts between MMDevice endpoint IDs and the device interface IDs the policy API uses.</summary>
public static class DeviceIdFormat
{
    public const string MmDevApiToken = @"\\?\SWD#MMDEVAPI#";
    public const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";  // DEVINTERFACE_AUDIO_RENDER
    public const string CaptureInterfaceSuffix = "#{2eef81be-33fa-4800-9670-1cd474972c3f}"; // DEVINTERFACE_AUDIO_CAPTURE

    public static string Pack(string endpointId, AudioFlow flow) =>
        MmDevApiToken + endpointId + (flow == AudioFlow.Render ? RenderInterfaceSuffix : CaptureInterfaceSuffix);

    public static string? Unpack(string? deviceInterfaceId)
    {
        if (string.IsNullOrWhiteSpace(deviceInterfaceId)) return null;
        var s = deviceInterfaceId;
        if (s.StartsWith(MmDevApiToken, StringComparison.OrdinalIgnoreCase)) s = s[MmDevApiToken.Length..];
        if (s.EndsWith(RenderInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) s = s[..^RenderInterfaceSuffix.Length];
        else if (s.EndsWith(CaptureInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) s = s[..^CaptureInterfaceSuffix.Length];
        return s;
    }
}

/// <summary>
/// Real implementation over the undocumented WinRT factory "Windows.Media.Internal.AudioPolicyConfig"
/// (the same approach EarTrumpet uses). Called through raw vtable slots, because .NET 8 dropped built-in
/// WinRT/HSTRING marshalling. Two interface GUIDs exist: Win10 21H2+/Win11, and older builds; we try both.
///
/// WARNING: Set/Clear persist in Windows per application. Only call them on an explicit user action.
/// </summary>
public sealed unsafe class WindowsAudioPolicyConfig : IAudioPolicyConfig
{
    private const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
    private static readonly Guid Iid21H2 = new("ab3d4648-e242-459f-b02f-541c70306324");
    private static readonly Guid IidDownlevel = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");

    // vtable: IUnknown(3) + IInspectable(3) + 19 methods we don't use, then:
    private const int SlotSet = 25;
    private const int SlotGet = 26;
    private const int SlotClearAll = 27;

    private readonly object _lock = new();
    private IntPtr _factory;

    public string? InterfaceVariant { get; private set; }

    private IntPtr Factory()
    {
        lock (_lock)
        {
            if (_factory != IntPtr.Zero) return _factory;
            _ = RoInitialize(1); // RO_INIT_MULTITHREADED; S_FALSE / RPC_E_CHANGED_MODE are fine
            var hs = CreateHString(ClassName);
            try
            {
                foreach (var (iid, name) in new[] { (Iid21H2, "21H2+"), (IidDownlevel, "downlevel") })
                {
                    var g = iid;
                    if (RoGetActivationFactory(hs, ref g, out var f) >= 0 && f != IntPtr.Zero)
                    {
                        _factory = f;
                        InterfaceVariant = name;
                        return f;
                    }
                }
            }
            finally
            {
                WindowsDeleteString(hs);
            }
            throw new PlatformNotSupportedException("IAudioPolicyConfigFactory is not available on this Windows build.");
        }
    }

    private static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

    public void SetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role, string? deviceInterfaceId)
    {
        var f = Factory();
        var hs = string.IsNullOrEmpty(deviceInterfaceId) ? IntPtr.Zero : CreateHString(deviceInterfaceId);
        try
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)Slot(f, SlotSet);
            Marshal.ThrowExceptionForHR(fn(f, processId, (int)flow, (int)role, hs));
        }
        finally
        {
            if (hs != IntPtr.Zero) WindowsDeleteString(hs);
        }
    }

    public string? GetPersistedDefaultAudioEndpoint(uint processId, AudioFlow flow, AudioRole role)
    {
        var f = Factory();
        IntPtr hs = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)Slot(f, SlotGet);
        var hr = fn(f, processId, (int)flow, (int)role, &hs);
        if (hr < 0) return null;
        try
        {
            if (hs == IntPtr.Zero) return null;
            var p = WindowsGetStringRawBuffer(hs, out var len);
            return len == 0 ? null : new string((char*)p, 0, (int)len);
        }
        finally
        {
            if (hs != IntPtr.Zero) WindowsDeleteString(hs);
        }
    }

    public void ClearAllPersistedApplicationDefaultEndpoints()
    {
        var f = Factory();
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(f, SlotClearAll);
        Marshal.ThrowExceptionForHR(fn(f));
    }

    private static IntPtr CreateHString(string s)
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(s, (uint)s.Length, out var h));
        return h;
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
