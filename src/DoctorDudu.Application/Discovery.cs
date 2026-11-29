namespace DoctorDudu.Application;

/// <summary>A device the adb server lists that cannot be read yet, with a plain-English reason.</summary>
public sealed record WaitingDevice(string Label, string Reason)
{
    /// <summary>Set when the owner can add (enrol) this device so Doctor Dudu may read it. An opaque keyed value, never a serial.</summary>
    public string? EnrolKey { get; init; }
    /// <summary>Set when a different box answered where an enrolled one was: adding it replaces the old one.</summary>
    public bool IsReplacement { get; init; }
    public bool CanAdd => EnrolKey is not null;
    /// <summary>A box already added elsewhere answering at a new address (DD-085).</summary>
    public bool IsMove { get; init; }
    public string AddText => IsMove ? "Same box, it moved" : IsReplacement ? "Trust this box instead" : "Add this box";
}

public sealed record DiscoveryResult(IReadOnlyList<IDeviceSource> Sources, IReadOnlyList<WaitingDevice> Waiting, string? Problem);

/// <summary>Finds devices to read. Demo mode returns the simulated boxes; live mode asks the local adb server.</summary>
public interface IDeviceDiscovery
{
    bool IsLive { get; }
    Task<DiscoveryResult> DiscoverAsync(CancellationToken ct);
    /// <summary>Asks adb to connect to a box on the local network. Returns adb's own reply text.</summary>
    Task<string> ConnectAsync(string address, CancellationToken ct);
    /// <summary>The owner adds a listed device, so it may be read (and, if the owner later allows it, changed).</summary>
    void Enrol(string enrolKey) { }
}
