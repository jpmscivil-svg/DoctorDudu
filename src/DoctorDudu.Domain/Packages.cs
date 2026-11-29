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

public sealed record PackageObservation(
    string PackageId,
    int UserId,
    EnabledState EnabledState,
    bool Installed,
    bool IsSystem,
    string? VersionName,
    long? VersionCode,
    string Source,
    DateTimeOffset ObservedAt);
