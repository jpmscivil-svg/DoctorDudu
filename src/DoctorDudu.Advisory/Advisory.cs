using DoctorDudu.Domain;
using DoctorDudu.Knowledge;

namespace DoctorDudu.Advisory;

/// <summary>A claim must name the document it came from and quote it exactly.</summary>
public sealed record Claim(string Text, string DocId, string Quote);

public sealed record EvidenceDocument(string DocId, string Title, string Text, string Provenance);

public enum AdvisorMode
{
    /// <summary>Offline: explains what the catalogue says. Not an investigation.</summary>
    CatalogueExplanation,
    /// <summary>Future: a local model working on fetched public documents. Not available in G1.</summary>
    LocalModelInvestigation,
}

public sealed record Explanation(
    string PackageId,
    AdvisorMode Mode,
    string Title,
    IReadOnlyList<Claim> VerifiedClaims,
    IReadOnlyList<(Claim Claim, string Why)> RejectedClaims,
    IReadOnlyList<EvidenceDocument> Documents,
    string Limitation);

/// <summary>An advisor explains. It has no access to devices, storage, network or the action policy.</summary>
public interface IAdvisor
{
    AdvisorMode Mode { get; }
    Task<Explanation> ExplainAsync(string packageId, Recommendation recommendation, CancellationToken ct);
}

/// <summary>
/// Checks claims mechanically: the cited document must exist and contain the quote exactly.
/// A match proves where a sentence came from, not that it is true (finding DD-035).
/// </summary>
public static class ClaimValidator
{
    public const int MinQuoteLength = 8;

    public static (List<Claim> Verified, List<(Claim, string)> Rejected) Validate(
        IEnumerable<Claim> claims, IReadOnlyDictionary<string, EvidenceDocument> documents, string subjectPackageId)
    {
        var verified = new List<Claim>();
        var rejected = new List<(Claim, string)>();
        foreach (var c in claims)
        {
            if (!documents.TryGetValue(c.DocId, out var doc)) { rejected.Add((c, "Cites a document that was not retrieved.")); continue; }
            if (c.Quote.Length < MinQuoteLength) { rejected.Add((c, "Quote too short to check.")); continue; }
            if (!Normalise(doc.Text).Contains(Normalise(c.Quote), StringComparison.Ordinal)) { rejected.Add((c, "Quote not found in the cited document.")); continue; }
            if (!c.DocId.Contains(subjectPackageId, StringComparison.Ordinal) && !doc.Text.Contains(subjectPackageId, StringComparison.Ordinal))
            { rejected.Add((c, "Cited document is not about this package.")); continue; }
            verified.Add(c);
        }
        return (verified, rejected);
    }

    private static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>The offline G1 advisor: restates catalogue facts as cited claims. Says plainly when there are none.</summary>
public sealed class CatalogueExplainer(Catalogue catalogue) : IAdvisor
{
    public AdvisorMode Mode => AdvisorMode.CatalogueExplanation;

    public Task<Explanation> ExplainAsync(string packageId, Recommendation recommendation, CancellationToken ct)
    {
        var entry = catalogue.Find(packageId);
        if (entry is null)
        {
            return Task.FromResult(new Explanation(packageId, Mode, "No evidence available", [], [], [],
                "Doctor Dudu has no catalogue information about this app, so nothing is asserted about what it does. " +
                "Switch on online research and press Look it up to see what public sources say."));
        }

        var docs = new List<EvidenceDocument>
        {
            new($"catalogue:{packageId}:entry", entry.Label,
                $"{packageId}. {entry.Purpose} {entry.WhatYouLose}", entry.Evidence.FirstOrDefault()?.Provenance ?? Catalogue.SeedProvenance),
        };
        docs.AddRange(entry.Evidence.Select(e => new EvidenceDocument($"catalogue:{packageId}:{e.EvidenceId}", e.SourceName, e.Claim, e.Provenance)));
        var byId = docs.ToDictionary(d => d.DocId, StringComparer.Ordinal);

        var claims = new List<Claim>
        {
            new($"What it is: {entry.Purpose}", docs[0].DocId, entry.Purpose),
            new($"If switched off: {entry.WhatYouLose}", docs[0].DocId, entry.WhatYouLose),
        };
        claims.AddRange(entry.Evidence.Select(e => new Claim(e.Claim, $"catalogue:{packageId}:{e.EvidenceId}", e.Claim)));

        var (verified, rejected) = ClaimValidator.Validate(claims, byId, packageId);
        return Task.FromResult(new Explanation(packageId, Mode, $"Catalogue explanation: {entry.Label}", verified, rejected, docs,
            "This explains Doctor Dudu's own catalogue (not an investigation); each sentence shows its source. Switch on online research and press Look it up for what public sources say."));
    }
}
