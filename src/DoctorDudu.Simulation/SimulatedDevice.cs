using DoctorDudu.Android.Read;
using DoctorDudu.Domain;

namespace DoctorDudu.Simulation;

/// <summary>Deliberate output irregularities so every observation status can be seen in the demo.</summary>
public enum DumpQuirk
{
    None,
    DuplicateBlock,
    MissingUserLine,
    HiddenSystemCopy,
    Denied,
}

public sealed record SimulatedPackage(
    string PackageId,
    bool IsSystem,
    string VersionName,
    long VersionCode,
    EnabledState State,
    DumpQuirk Quirk = DumpQuirk.None,
    bool Installed = true)
{
    /// <summary>The "lastUpdateTime" the dump shows (tests change it to simulate a reinstall at the same version).</summary>
    public string? InstallTime { get; init; }
}

public enum SettingPresence { Value, LiteralNullOrAbsent, Unsupported }

public sealed record SimulatedSetting(SettingsNamespace Namespace, string Key, SettingPresence Presence, string? Value = null);

/// <summary>A synthetic Android TV box. Every value here is invented for the demo.</summary>
public sealed record SimulatedDevice(
    Guid DeviceId,
    string Alias,
    string Manufacturer,
    string Model,
    string Fingerprint,
    string AndroidRelease,
    int Sdk,
    string Serial,
    string IdentitySeed,
    bool VendorExtraKeys,
    long MemTotalKb,
    long MemAvailableKb,
    long DataSizeKb,
    long DataUsedKb,
    string? ThermalStatus,
    IReadOnlyList<SimulatedPackage> Packages,
    IReadOnlyList<SimulatedSetting> Settings)
{
    /// <summary>Apps blocked from running in the background (app op RUN_ANY_IN_BACKGROUND = ignore).</summary>
    public IReadOnlySet<string> BackgroundBlocked { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>The kernel's boot id (changes on every restart). Null: the box does not let the shell read it.</summary>
    public string? BootId { get; init; } = "5b1f0c2e-0d4a-4c9e-9f00-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(IdentitySeed)))[..12];
}
