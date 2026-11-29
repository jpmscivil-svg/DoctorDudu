using DoctorDudu.Application;

namespace DoctorDudu.Simulation;

/// <summary>Demo mode: the two synthetic boxes, always. Connecting is not possible.</summary>
public sealed class DemoDiscovery(IReadOnlyList<IDeviceSource> sources) : IDeviceDiscovery
{
    public bool IsLive => false;
    public Task<DiscoveryResult> DiscoverAsync(CancellationToken ct) => Task.FromResult(new DiscoveryResult(sources, [], null));
    public Task<string> ConnectAsync(string address, CancellationToken ct) => Task.FromResult("Demo mode cannot connect to real devices.");
}
