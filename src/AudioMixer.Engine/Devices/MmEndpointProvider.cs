using NAudio.CoreAudioApi;

namespace AudioMixer.Engine.Devices;

/// <summary>Reads endpoints through the Windows MMDevice API (via NAudio). Read-only; never changes anything.</summary>
public sealed class MmEndpointProvider : IEndpointProvider
{
    internal static readonly PropertyKey DeviceDescKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    internal static readonly PropertyKey InterfaceNameKey = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 6);
    internal static readonly PropertyKey DevicePathKey = new(new Guid("233164c8-1b2c-4c7d-bc68-b671687a2567"), 1);

    public IReadOnlyList<EndpointInfo> GetEndpoints()
    {
        var list = new List<EndpointInfo>();
        using var enumerator = new MMDeviceEnumerator();
        var mask = DeviceState.Active | DeviceState.Unplugged | DeviceState.Disabled;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.All, mask))
        {
            using (device)
            {
                try
                {
                    var props = device.Properties;
                    list.Add(new EndpointInfo(
                        device.ID,
                        SafeFriendlyName(device),
                        ReadString(props, DeviceDescKey),
                        ReadString(props, InterfaceNameKey),
                        ReadString(props, DevicePathKey),
                        device.DataFlow == DataFlow.Render ? EndpointFlow.Render : EndpointFlow.Capture,
                        device.State == DeviceState.Active));
                }
                catch
                {
                    // A device can vanish mid-enumeration; skip it.
                }
            }
        }
        return list;
    }

    public string? GetDefaultEndpointId(EndpointFlow flow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var df = flow == EndpointFlow.Render ? DataFlow.Render : DataFlow.Capture;
            if (!enumerator.HasDefaultAudioEndpoint(df, Role.Console)) return null;
            using var d = enumerator.GetDefaultAudioEndpoint(df, Role.Console);
            return d.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeFriendlyName(MMDevice d)
    {
        try { return d.FriendlyName; } catch { return d.ID; }
    }

    private static string? ReadString(PropertyStore props, PropertyKey key)
    {
        try
        {
            if (!props.Contains(key)) return null;
            return props[key].Value as string;
        }
        catch
        {
            return null;
        }
    }
}
