using AudioMixer.Engine.Backends;
using AudioMixer.Engine.Devices;
using AudioMixer.Helper;

namespace AudioMixer.Tests.Helper;

/// <summary>
/// Read-only check of the helper's own COM interop against the real machine: it must see the same description and
/// device path as the app. Nothing is written. Passes trivially on a machine without VAC.
/// </summary>
public class MmEndpointStoreReadTests
{
    [Fact]
    public void Helper_reads_the_same_vac_endpoint_properties_as_the_app()
    {
        var vac = new MmEndpointProvider().GetEndpoints().Where(new VacBackend().Owns).Where(e => e.IsActive).ToList();
        if (vac.Count == 0) return; // no VAC here
        var store = new MmEndpointStore();
        foreach (var e in vac.Take(4))
        {
            var h = store.Find(e.Id);
            Assert.NotNull(h);
            Assert.Equal(e.DeviceDescription, h!.DeviceDescription);
            Assert.Equal(e.DevicePath, h.DevicePath);
            Assert.Equal(e.Flow == EndpointFlow.Render, h.IsRender);
            Assert.True(RenameHandler.IsVac(h));
        }
        Assert.Null(store.Find("{0.0.0.00000000}.{99999999-2222-3333-4444-555555555555}"));
    }
}
