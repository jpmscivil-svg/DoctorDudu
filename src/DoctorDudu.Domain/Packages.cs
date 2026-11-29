using System.Text.RegularExpressions;

namespace DoctorDudu.Domain;

/// <summary>
/// Android per-user package enabled state. Integer values match
/// PackageManager.COMPONENT_ENABLED_STATE_* and the "enabled=" field of dumpsys package.
/// </summary>
public enum EnabledState
{
    Default = 0,
    Enabled = 1,
    Disabled = 2,
    DisabledUser = 3,
    DisabledUntilUsed = 4,
}

public static class EnabledStateText
{
    public static bool IsEffectivelyEnabled(EnabledState s) => s is EnabledState.Default or EnabledState.Enabled;

    public static string Describe(EnabledState s) => s switch
    {
        EnabledState.Default => "Enabled (default)",
        EnabledState.Enabled => "Enabled (explicitly)",
        EnabledState.Disabled => "Disabled (by system or app)",
        EnabledState.DisabledUser => "Disabled by user",
        EnabledState.DisabledUntilUsed => "Disabled until used",
        _ => "Unknown",
    };
}

/// <summary>Strict validation of Android package identifiers before they reach any command template.</summary>
public static partial class PackageId
{
    public const int MaxLength = 255;

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();

    public static bool IsValid(string? candidate) =>
        candidate is not null && candidate.Length <= MaxLength && Grammar().IsMatch(candidate);

    public static string Require(string? candidate) =>
        IsValid(candidate) ? candidate! : throw new ArgumentException("Invalid Android package id.", nameof(candidate));
}

/// <summary>
/// Which install of an app this is (DD-117): its code path and install/update times from the package dump. A reinstall or
/// update changes them. Corroboration, not an unforgeable identity.
/// </summary>
public sealed record InstallEvidence(string CodePath, string FirstInstallTime, string LastUpdateTime)
{
    /// <summary>A compact form for the record (hashed, so paths are not stored).</summary>
    public string Fingerprint() => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(CodePath + "|" + FirstInstallTime + "|" + LastUpdateTime)))[..32];
}

public sealed record PackageObservation(
    string PackageId,
    int UserId,
    EnabledState EnabledState,
    bool Installed,
    bool IsSystem,
    string? VersionName,
    long? VersionCode,
    string Source,
    DateTimeOffset ObservedAt)
{
    /// <summary>The install evidence from the same dump, when all three fields were read once each.</summary>
    public InstallEvidence? Install { get; init; }
}
