namespace DoctorDudu.Application;

/// <summary>A device the adb server lists that cannot be read yet, with a plain-English reason.</summary>
public sealed record WaitingDevice(string Label, string Reason);

public sealed record DiscoveryResult(IReadOnlyList<IDeviceSource> Sources, IReadOnlyList<WaitingDevice> Waiting, string? Problem);

/// <summary>Finds devices to read. Demo mode returns the simulated boxes; live mode asks the local adb server.</summary>
public interface IDeviceDiscovery
{
    bool IsLive { get; }
    Task<DiscoveryResult> DiscoverAsync(CancellationToken ct);
    /// <summary>Asks adb to connect to a box on the local network. Returns adb's own reply text.</summary>
    Task<string> ConnectAsync(string address, CancellationToken ct);
}
