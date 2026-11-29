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
    bool Installed = true);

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
    IReadOnlyList<SimulatedSetting> Settings);
