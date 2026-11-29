using System.Text.Json;
using DoctorDudu.Domain;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Application;

/// <summary>What online research concluded for one app, and the quotes it rests on.</summary>
public sealed record ResearchSummary(
    DateTimeOffset At,
    SuggestedDecision? Suggestion,
    string Headline,
    IReadOnlyList<string> Reasons,
    EvidenceScope Scope,
    IReadOnlyList<ResearchFinding> Findings,
    IReadOnlyList<ResearchSourceResult> Sources);

/// <summary>
/// Deterministic rules from the sources' own structure (no AI). Order: protected first, then feature-losing,
/// then tested-on-this-model, then general risk ratings. Research can settle an "Investigate"; it never
/// overrides Doctor Dudu's protected list or turns a Keep into a switch-off.
/// </summary>
public static class ResearchAdvisor
{
    public static ResearchSummary Conclude(ResearchReport r, CatalogueEntry? entry, PackageObservation? state)
    {
        var f = r.Findings;
        ResearchFinding? First(ResearchSignal s) => f.FirstOrDefault(x => x.Signal == s);
        string Q(ResearchFinding x) => $"{x.Source}: \"{x.Quote}\"";
        ResearchSummary Make(SuggestedDecision? s, string headline, EvidenceScope scope, params string?[] reasons) =>
            new(r.At, s, headline, reasons.Where(x => x is not null).Select(x => x!).ToList(), scope, f, r.Sources);

        if (entry is { } e && (e.Protected || e.Risk == RiskTier.Critical))
            return Make(SuggestedDecision.Keep, "Keep - protected by Doctor Dudu", EvidenceScope.Generic, "Doctor Dudu's own catalogue marks it as needed for the box to work.");
        if (First(ResearchSignal.Protected) is { } p)
            return Make(SuggestedDecision.Keep, "Keep - a reviewed source says to leave it alone", p.SameModel ? EvidenceScope.SameModel : EvidenceScope.Generic, Q(p));
        if (First(ResearchSignal.PersonalChoiceOnThisModel) is { } pc)
            return Make(SuggestedDecision.Keep, "Keep unless you never use this feature", EvidenceScope.SameModel, Q(pc), "On this model it was left on by owners who use the feature.");
        if (First(ResearchSignal.HighRisk) is { } hr)
            return Make(SuggestedDecision.Keep, "Keep - reported as risky to switch off", EvidenceScope.Generic, Q(hr));
        if (First(ResearchSignal.SwitchedOffOnThisModel) is { } so)
            return Make(SuggestedDecision.DisableCandidate, "Candidate to switch off - switched off on this model", EvidenceScope.SameModel, Q(so),
                "From a tested list for this box model. Not yet tried on your box.");
        if (First(ResearchSignal.MediumRisk) is { } mr)
            return Make(SuggestedDecision.Keep, "Keep unless you don't use it", EvidenceScope.Generic, Q(mr));
        if (First(ResearchSignal.LowRisk) is { } lr)
            return Make(SuggestedDecision.DisableCandidate, "Candidate to switch off - general reports say low risk", EvidenceScope.Generic, Q(lr),
                "General reports, not tested on this model. Switching off can be undone.");
        if (state is { IsSystem: false })
        {
            var listing = f.FirstOrDefault(x => x.Context == "Publisher's description");
            return Make(SuggestedDecision.Keep, "Keep if you use it - you installed it", EvidenceScope.Generic,
                listing is null ? null : Q(listing), "It is your app, not part of the box's software: your call.");
        }
        return f.Count == 0
            ? Make(null, "Still unclear - nothing found in the reviewed sources", EvidenceScope.Unknown)
            : Make(null, "Still unclear - found information, but nothing that decides it", EvidenceScope.Generic, f.Take(2).Select(Q).ToArray());
    }

    private static readonly JsonSerializerOptions Json = new();

    public static string Serialize(ResearchReport report) => JsonSerializer.Serialize(report, Json);

    public static ResearchReport? Deserialize(string payload)
    {
        try { return JsonSerializer.Deserialize<ResearchReport>(payload, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// For an app Doctor Dudu has no catalogue entry for, research becomes a provisional entry, so the gate can
    /// reason about it. Protected findings make it protected; a keep-for-a-feature finding makes it Caution.
    /// </summary>
    public static CatalogueEntry? ProvisionalEntry(string packageId, ResearchSummary s, string? model)
    {
        if (s.Suggestion is null) return null;
        var title = WebResearch.CleanPlayTitle(s.Findings.FirstOrDefault(x => x.Context == "Listing title")?.Quote); // older records kept the suffix
        var about = s.Findings.FirstOrDefault(x => x.Context.StartsWith("What it is", StringComparison.Ordinal) || x.Context == "Publisher's description")?.Quote;
        var isProtected = s.Findings.Any(x => x.Signal == ResearchSignal.Protected);
        var risk = isProtected ? RiskTier.Critical : s.Suggestion == SuggestedDecision.DisableCandidate ? RiskTier.Optional : RiskTier.Caution;
        var evidence = s.Findings.Select((x, i) => new EvidenceItem($"research:{packageId}:{i}", x.Quote, x.SameModel ? model : null, null,
            x.Source, x.Url, null, x.Licence, $"Found by Look it up on {s.At.ToLocalTime():d MMM yyyy}. Quoted from the source; not checked by Doctor Dudu.")).ToList();
        return new CatalogueEntry(packageId, title ?? packageId, about ?? "Not described by the reviewed sources.",
            "Whatever this app does for you.", risk, isProtected, [], [], evidence);
    }
}
