namespace DoctorDudu.Application;

/// <summary>One app on an LG webOS TV, as the TV lists it.</summary>
public sealed record LgApp(string Id, string Title, string? Version, bool IsSystem, bool Removable, bool Visible)
{
    /// <summary>Who published it, as the TV lists it (the store's vendor field).</summary>
    public string? Vendor { get; init; }
}

/// <summary>What Doctor Dudu read from an LG TV. Read only: nothing on the TV is changed.</summary>
public sealed record LgTvReport(
    string Address,
    string? Model,
    string? WebOsVersion,
    string? Firmware,
    string? Country,
    IReadOnlyList<LgApp> Apps,
    string? ForegroundApp,
    bool Encrypted,
    IReadOnlyList<string> Problems,
    DateTimeOffset ReadAt);

/// <summary>Reads an LG webOS TV over LG's local remote-control connection. Implemented by the webOS transport.</summary>
public interface ILgTvConnector
{
    /// <summary>Pairs if needed (the TV asks the owner to accept), then reads model, versions and apps.</summary>
    Task<LgTvReport> ReadAsync(string address, IProgress<string>? progress, CancellationToken ct);

    /// <summary>Opens the Settings app on the TV for the owner to use with the remote. Changes nothing by itself.</summary>
    Task<string> OpenSettingsAsync(string address, CancellationToken ct);

    /// <summary>The key the TV's checklist is kept under: tied to its pairing and pinned certificate; null when there is none (DD-094/112).</summary>
    string? RecordKey(string address) => null;

    /// <summary>Opens Software Update on the TV, so the owner can check with the remote. Changes nothing by itself.</summary>
    Task<string> OpenSoftwareUpdateAsync(string address, CancellationToken ct) => Task.FromResult("Not available.");
}

/// <summary>
/// The strict read-only build's LG connector (DD-110): reads pass through; opening anything on the TV is refused here,
/// at the composition boundary, so no launch request can be sent whatever the screens or a direct call ask for.
/// </summary>
public sealed class ReadOnlyLgConnector(ILgTvConnector inner) : ILgTvConnector
{
    public const string Refused = "This read-only build of Doctor Dudu does not open anything on the TV.";
    public Task<LgTvReport> ReadAsync(string address, IProgress<string>? progress, CancellationToken ct) => inner.ReadAsync(address, progress, ct);
    public Task<string> OpenSettingsAsync(string address, CancellationToken ct) => Task.FromResult(Refused);
    public Task<string> OpenSoftwareUpdateAsync(string address, CancellationToken ct) => Task.FromResult(Refused);
    public string? RecordKey(string address) => inner.RecordKey(address);
}

/// <summary>The TV could not be reached, refused, or did not finish pairing. The message is for the owner.</summary>
public sealed class LgTvConnectionException(string message) : Exception(message);
