using DoctorDudu.Domain;

namespace DoctorDudu.Knowledge;

/// <summary>
/// Deterministic, offline recommendations. Rules, in order:
/// unknown -> Investigate; protected/critical -> Keep; needed by an installed protected package -> Keep;
/// caution -> Keep (with what you lose); unknown risk -> Investigate; optional with evidence for this exact
/// firmware or model -> Disable candidate; optional with only generic or other-model evidence -> Investigate.
/// A recommendation is advice only; it never makes an action available.
/// </summary>
public sealed class Recommender(Catalogue catalogue)
{
    public Recommendation Recommend(string packageId, PackageObservation? state, string? model, string? build,
        IReadOnlySet<string> installedPackages)
    {
        var entry = catalogue.Find(packageId);
        if (entry is null)
        {
            var reasons = new List<string> { "There is no catalogue evidence about this package." };
            if (state is { IsSystem: false }) reasons.Add("It was installed by you or an app store. Decide whether you still use it.");
            else reasons.Add("It is a system package, so treat it with care until it is understood.");
            return new(packageId, SuggestedDecision.Investigate, "Unknown package - investigate", reasons, EvidenceScope.Unknown);
        }

        var best = entry.Evidence.Count == 0
            ? EvidenceScope.Unknown
            : entry.Evidence.Select(e => e.ScopeFor(model, build)).Min();

        if (entry.Protected || entry.Risk == RiskTier.Critical)
            return new(packageId, SuggestedDecision.Keep, "Keep - needed for the device to work",
                [$"{entry.Label} is protected.", entry.WhatYouLose], best);

        var protectedDependants = entry.NeededBy
            .Where(n => installedPackages.Contains(n.PackageId) && catalogue.Find(n.PackageId) is { } dep && (dep.Protected || dep.Risk == RiskTier.Critical))
            .ToList();
        if (protectedDependants.Count > 0)
            return new(packageId, SuggestedDecision.Keep, "Keep - a protected package depends on it",
                protectedDependants.Select(d => $"Needed by {catalogue.Find(d.PackageId)!.Label}: {d.Reason}").ToList(), best);

        var already = state?.EnabledState == EnabledState.DisabledUser ? "It is already disabled." : null;

        switch (entry.Risk)
        {
            case RiskTier.Caution:
                return new(packageId, SuggestedDecision.Keep, "Keep unless you never use this feature",
                    Compact([$"If switched off: {entry.WhatYouLose}", already]), best);
            case RiskTier.Unknown:
                return new(packageId, SuggestedDecision.Investigate, "Investigate - risk not established",
                    Compact(["The catalogue has no risk assessment for this package.", already]), best);
        }

        if (best is EvidenceScope.ExactBuild or EvidenceScope.SameModel)
            return new(packageId, SuggestedDecision.DisableCandidate, "Candidate to switch off",
                Compact([EvidenceScopeText.Describe(best) + ".", $"If switched off: {entry.WhatYouLose}", already]), best);

        return new(packageId, SuggestedDecision.Investigate, "Investigate - evidence is not specific to this device",
            Compact([EvidenceScopeText.Describe(best) + ".", "A candidate needs evidence for this model or firmware.", already]), best);
    }

    private static List<string> Compact(IEnumerable<string?> items) => items.Where(i => i is not null).Select(i => i!).ToList();
}
