namespace AudioMixer.Engine.Devices;

public enum EndpointFlow
{
    Render,
    Capture,
}

/// <summary>
/// Plain snapshot of a Windows audio endpoint. Decoupled from NAudio so backends and tests can work on fake data.
/// </summary>
/// <param name="Id">MMDevice endpoint ID, e.g. {0.0.0.00000000}.{guid}.</param>
/// <param name="FriendlyName">Full UI name, e.g. "Line 1 (Virtual Audio Cable)".</param>
/// <param name="DeviceDescription">PKEY_Device_DeviceDesc, e.g. "Line 1" or "Headphones".</param>
/// <param name="InterfaceName">Interface name {b3f8fa53-0004-438e-9003-51a46e139bfc},6, e.g. "Virtual Audio Cable".</param>
/// <param name="DevicePath">KS filter device path {233164c8-1b2c-4c7d-bc68-b671687a2567},1 (contains the driver GUID).</param>
/// <param name="IsActive">DEVICE_STATE_ACTIVE.</param>
public sealed record EndpointInfo(
    string Id,
    string FriendlyName,
    string? DeviceDescription,
    string? InterfaceName,
    string? DevicePath,
    EndpointFlow Flow,
    bool IsActive);

public interface IEndpointProvider
{
    /// <summary>All endpoints (active and not), both flows.</summary>
    IReadOnlyList<EndpointInfo> GetEndpoints();

    /// <summary>Windows default endpoint ID for the console role, or null.</summary>
    string? GetDefaultEndpointId(EndpointFlow flow);
}
