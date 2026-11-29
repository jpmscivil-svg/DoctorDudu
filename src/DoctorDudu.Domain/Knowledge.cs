namespace DoctorDudu.Domain;

/// <summary>How closely a piece of evidence matches the device being looked at.</summary>
public enum EvidenceScope
{
    ExactBuild,
    SameModel,
    OtherModel,
    Generic,
    Unknown,
}

public enum RiskTier
{
    /// <summary>Needed for the device to work (launcher, input, network, setup, DRM...). Never a candidate.</summary>
    Critical,
    /// <summary>Removing it loses a feature someone may rely on.</summary>
    Caution,
    /// <summary>Optional extra; evidence suggests it can be switched off.</summary>
    Optional,
    /// <summary>Not enough evidence.</summary>
    Unknown,
}

public enum OwnerDecision
{
    None,
    Keep,
    Investigate,
}

public sealed record EvidenceItem(
    string EvidenceId,
    string Claim,
    string? AppliesToModel,
    string? AppliesToBuild,
    string SourceName,
    string? SourceUrl,
    string? Revision,
    string Licence,
    string Provenance)
{
    /// <summary>How closely this evidence matches a given device (exact build beats model beats generic).</summary>
    public EvidenceScope ScopeFor(string? deviceModel, string? deviceBuild)
    {
        if (AppliesToBuild is not null)
            return string.Equals(AppliesToBuild, deviceBuild, StringComparison.Ordinal) ? EvidenceScope.ExactBuild : EvidenceScope.OtherModel;
        if (AppliesToModel is not null)
            return string.Equals(AppliesToModel, deviceModel, StringComparison.Ordinal) ? EvidenceScope.SameModel : EvidenceScope.OtherModel;
        return EvidenceScope.Generic;
    }
}

public static class EvidenceScopeText
{
    public static string Describe(EvidenceScope scope) => scope switch
    {
        EvidenceScope.ExactBuild => "Seen on this exact firmware",
        EvidenceScope.SameModel => "Seen on this model",
        EvidenceScope.OtherModel => "Seen on a different model or firmware",
        EvidenceScope.Generic => "General information, not device-specific",
        _ => "No evidence",
    };
}

public sealed record DependencyEdge(string PackageId, string Reason, string Provenance);

/// <summary>A sourced sentence about a box model (firmware history, connection quirks).</summary>
public sealed record DeviceNote(string Text, string SourceName, string? SourceUrl, string Licence);

public sealed record FirmwareRelease(string Name, string Android, string SecurityPatch, string BuildFingerprint);

/// <summary>What Doctor Dudu knows about one box model, with sources.</summary>
public sealed record DeviceProfile(string Model, string Name, FirmwareRelease? NewestKnown, IReadOnlyList<DeviceNote> FirmwareNotes, IReadOnlyList<DeviceNote> ConnectionNotes);

public sealed record CatalogueEntry(
    string PackageId,
    string Label,
    string Purpose,
    string WhatYouLose,
    RiskTier Risk,
    bool Protected,
    IReadOnlyList<DependencyEdge> DependsOn,
    IReadOnlyList<DependencyEdge> NeededBy,
    IReadOnlyList<EvidenceItem> Evidence);

public enum SuggestedDecision
{
    Keep,
    Investigate,
    DisableCandidate,
}

public sealed record Recommendation(
    string PackageId,
    SuggestedDecision Suggestion,
    string Headline,
    IReadOnlyList<string> Reasons,
    EvidenceScope BestEvidenceScope);
