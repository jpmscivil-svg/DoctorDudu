using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DoctorDudu.Evidence.Fetch;

/// <summary>What a finding says about switching the app off, read from the source's own structure (not guessed from prose).</summary>
public enum ResearchSignal
{
    None,
    /// <summary>The source lists it as protected or says to leave it alone.</summary>
    Protected,
    /// <summary>Switched off on boxes of this model in a tested list.</summary>
    SwitchedOffOnThisModel,
    /// <summary>Kept or listed as a personal choice on this model: switching it off loses a feature.</summary>
    PersonalChoiceOnThisModel,
    /// <summary>A general catalogue rates switching it off as low risk.</summary>
    LowRisk,
    MediumRisk,
    HighRisk,
}

/// <summary>One short quote from a reviewed public source, exactly as it appears there.</summary>
public sealed record ResearchFinding(string Source, string Licence, string Url, string Quote, string Context, ResearchSignal Signal = ResearchSignal.None, bool SameModel = false);

/// <summary>What happened with one source: found something, nothing about this app, not listed, or not reached.</summary>
public sealed record ResearchSourceResult(string Source, string Url, string Outcome)
{
    /// <summary>SHA-256 of the exact document the quotes were checked against, and when it was retrieved (DD-097).</summary>
    public string? Sha256 { get; init; }
    public DateTimeOffset? RetrievedAt { get; init; }
}

public sealed record ResearchReport(string PackageId, DateTimeOffset At, IReadOnlyList<ResearchFinding> Findings, IReadOnlyList<ResearchSourceResult> Sources)
{
    /// <summary>The firmware the research was done for. On another firmware it is stale: shown, never used (DD-097).</summary>
    public string? Build { get; init; }
}

/// <summary>
/// "Look it up": reads the reviewed sources for one app and returns short, exact quotes. Only the app id leaves
/// this PC (in the Google Play address); the box model only chooses which pinned files to read and is never sent.
/// Nothing here is treated as verified; findings never change a recommendation.
/// </summary>
public static partial class WebResearch
{
    public const int MaxQuoteLength = 320;
    public const int MaxFindingsPerSource = 4;

    private const string TvSlimUrl = "https://raw.githubusercontent.com/jolabs40/TVSlim/c7a7f468b74ea5e0e03ddb3be25db556494b869d/TVSlim/core/src/main/assets/catalogue.json";
    private const string CytBase = "https://raw.githubusercontent.com/Gathin23/CleanYourTV/3de030ded68a046cd45a79aab9e53fb031ce639b/";

    /// <summary>Pinned CleanYourTV files per box model (chosen locally; the model is never sent anywhere).</summary>
    private static readonly Dictionary<string, string[]> CleanYourTvFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MIBOX4"] = ["examples/xiaomi-mi-box-s/debloat.txt", "docs/devices/xiaomi-mi-box-s.md"],
    };

    public static string PlayUrl(string packageId) => $"https://play.google.com/store/apps/details?id={packageId}&hl=en_GB";

    public static IReadOnlyList<string> PlannedUrls(string packageId, string? model)
    {
        var urls = new List<string> { TvSlimUrl };
        if (model is not null && CleanYourTvFiles.TryGetValue(model, out var files)) urls.AddRange(files.Select(f => CytBase + f));
        urls.Add(PlayUrl(packageId));
        return urls;
    }

    /// <summary>Looks one app up. Pass the same cache across a bulk run so shared files are fetched once.</summary>
    public static async Task<ResearchReport> RunAsync(IEvidenceFetcher fetcher, string packageId, string? model, TimeProvider clock, CancellationToken ct,
        Dictionary<string, FetchResult>? cache = null)
    {
        ArgumentNullException.ThrowIfNull(fetcher);
        if (!ValidPackage(packageId)) throw new ArgumentException("Invalid app id.", nameof(packageId));
        var findings = new List<ResearchFinding>();
        var sources = new List<ResearchSourceResult>();

        foreach (var url in PlannedUrls(packageId, model))
        {
            var (name, licence) = url switch
            {
                TvSlimUrl => ("TV Slim catalogue", "Apache-2.0"),
                _ when url.StartsWith(CytBase, StringComparison.Ordinal) => ("CleanYourTV (" + url[(url.LastIndexOf('/') + 1)..] + ")", "MIT"),
                _ => ("Google Play listing", "Publisher's own text, quoted"),
            };
            FetchResult result;
            var shared = !url.StartsWith("https://play.google.com/", StringComparison.Ordinal);
            if (shared && cache is not null && cache.TryGetValue(url, out var cached)) result = cached;
            else
            {
                result = await fetcher.FetchAsync(url, ct).ConfigureAwait(false);
                if (shared && cache is not null && result is FetchResult.Retrieved) cache[url] = result;
            }
            switch (result)
            {
                case FetchResult.Retrieved r:
                    // Every quote must appear verbatim in what was fetched (HTML entities decoded for web pages).
                    var isPlay = url.StartsWith("https://play.google.com/", StringComparison.Ordinal);
                    var haystack = Normalise(isPlay ? WebUtility.HtmlDecode(r.Document.Text) : r.Document.Text);
                    var found = (url == TvSlimUrl ? FromTvSlim(r.Document.Text, packageId)
                        : url.StartsWith(CytBase, StringComparison.Ordinal) ? FromText(r.Document.Text, packageId, url.EndsWith(".txt", StringComparison.Ordinal))
                        : FromPlay(r.Document.Text))
                        // JSON fields are exact by construction (parsed values); text and HTML are checked against the page.
                        .Where(f => f.Quote.Length >= 8 && (url == TvSlimUrl || haystack.Contains(Normalise(f.Quote), StringComparison.Ordinal)))
                        .Take(MaxFindingsPerSource)
                        .Select(f => new ResearchFinding(name, licence, url, Trim(f.Quote), f.Context, f.Signal, f.SameModel))
                        .ToList();
                    findings.AddRange(found);
                    sources.Add(new(name, url, found.Count == 0 ? "Nothing about this app" : $"{found.Count} mention{(found.Count == 1 ? "" : "s")}")
                    {
                        Sha256 = r.Document.Sha256,
                        RetrievedAt = r.Document.RetrievedAt,
                    });
                    break;
                case FetchResult.NotFound nf:
                    sources.Add(new(name, url, nf.Status == 404 ? "Not listed" : $"Not available (HTTP {nf.Status.ToString(CultureInfo.InvariantCulture)})"));
                    break;
                case FetchResult.Failed f:
                    sources.Add(new(name, url, "Not reached: " + f.Reason));
                    break;
                case FetchResult.Refused rf:
                    sources.Add(new(name, url, "Refused by the source rules: " + rf.Reason));
                    break;
                case FetchResult.Disabled:
                    sources.Add(new(name, url, "Online research is off"));
                    break;
            }
        }
        return new ResearchReport(packageId, clock.GetUtcNow(), findings, sources);
    }

    // ---- TV Slim: structured entry for this app ----
    private static IEnumerable<(string Quote, string Context, ResearchSignal Signal, bool SameModel)> FromTvSlim(string json, string packageId)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); } catch (JsonException) { yield break; }
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("entrees", out var entries) && entries.ValueKind == JsonValueKind.Array)
                foreach (var e in entries.EnumerateArray())
                {
                    if (Str(e, "paquet") != packageId) continue;
                    var signal = Str(e, "risque") switch
                    {
                        "aucun" or "faible" => ResearchSignal.LowRisk,
                        "moyen" => ResearchSignal.MediumRisk,
                        "eleve" => ResearchSignal.HighRisk,
                        _ => ResearchSignal.None,
                    };
                    var risk = Str(e, "risque") switch { "aucun" => "none", "faible" => "low", "moyen" => "medium", "eleve" => "high", var r => r ?? "not rated" };
                    if (Str(e, "description") is { Length: > 0 } d) yield return (d, $"What it is (risk of switching off: {risk})", signal, false);
                    if (Str(e, "effetDeBord") is { Length: > 0 } fx) yield return (fx, "Side effects reported", ResearchSignal.None, false);
                }
            if (doc.RootElement.TryGetProperty("proteges", out var prot) && prot.ValueKind == JsonValueKind.Array)
                foreach (var p in prot.EnumerateArray())
                    if (Str(p, "paquet") == packageId && Str(p, "raison") is { Length: > 0 } why) yield return (why, "Listed as protected", ResearchSignal.Protected, false);
        }
    }

    // ---- CleanYourTV: lines that mention the exact app id, with the section they are in ----
    /// <summary>
    /// CleanYourTV files for this model. In a tested list (debloat.txt) an active line means "switched off on these boxes",
    /// except under a "Personal choice" section or the launcher-replacement section; a commented line under "Already disabled"
    /// also means switched off; a "Leave alone" note means protected. Device notes (.md) give context only.
    /// </summary>
    private static IEnumerable<(string Quote, string Context, ResearchSignal Signal, bool SameModel)> FromText(string text, string packageId, bool testedList)
    {
        // Whole id only: "com.google.android.tv" must not match "com.google.android.tv.bugreportsender".
        var token = new Regex(@"(?<![A-Za-z0-9_.])" + Regex.Escape(packageId) + @"(?![A-Za-z0-9_]|\.[A-Za-z0-9_])", RegexOptions.CultureInvariant);
        string section = "";
        var previousBlank = true;
        var inLeaveAlone = false;
        foreach (var raw in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            var mentions = token.IsMatch(line);
            // A "Leave alone:" note can run over several indented comment lines.
            if (line.Contains("Leave alone", StringComparison.OrdinalIgnoreCase)) inLeaveAlone = true;
            else if (line.Length == 0 || line.StartsWith("# - ", StringComparison.Ordinal) || !line.StartsWith('#')) inLeaveAlone = false;
            if (!mentions && line.StartsWith("## ", StringComparison.Ordinal)) section = line.TrimStart('#', ' ');
            else if (!mentions && previousBlank && line.StartsWith("# ", StringComparison.Ordinal)) section = line.TrimStart('#', ' ');
            previousBlank = line.Length == 0;
            if (!mentions) continue;

            var signal = ResearchSignal.None;
            if (testedList)
            {
                var commented = line.StartsWith('#');
                if (inLeaveAlone) signal = ResearchSignal.Protected;
                else if (!commented && line.StartsWith(packageId, StringComparison.Ordinal))
                    signal = section.Contains("Personal choice", StringComparison.OrdinalIgnoreCase) ? ResearchSignal.PersonalChoiceOnThisModel
                        // Doctor Dudu never replaces the home screen, and a screensaver needs another chosen first.
                        : section.Contains("Stock", StringComparison.OrdinalIgnoreCase) && section.Contains("launcher", StringComparison.OrdinalIgnoreCase) ? ResearchSignal.Protected
                        : section.Contains("screensaver", StringComparison.OrdinalIgnoreCase) ? ResearchSignal.PersonalChoiceOnThisModel
                        : ResearchSignal.SwitchedOffOnThisModel;
                else if (commented && section.Contains("Already disabled", StringComparison.OrdinalIgnoreCase)) signal = ResearchSignal.SwitchedOffOnThisModel;
            }
            yield return (line.TrimStart('-', '*', ' '), section.Length == 0 ? "Mention" : "Section: " + section, signal, true);
        }
    }

    // ---- Google Play: the publisher's own title and description ----
    private static IEnumerable<(string Quote, string Context, ResearchSignal Signal, bool SameModel)> FromPlay(string html)
    {
        var title = CleanPlayTitle(Meta(html, "og:title", property: true));
        var description = Meta(html, "description", property: false) ?? Meta(html, "og:description", property: true);
        if (title is { Length: > 0 }) yield return (title, "Listing title", ResearchSignal.None, false);
        if (description is { Length: > 0 }) yield return (description, "Publisher's description", ResearchSignal.None, false);
    }

    /// <summary>Google Play titles end in " – Apps on Google Play"; the app's name is the part before it.</summary>
    public static string? CleanPlayTitle(string? title) =>
        title is null ? null : Regex.Replace(title, @"\s+[-\u2013\u2014]\s+Apps on Google Play\s*$", "", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase).Trim();

    private static string? Meta(string html, string name, bool property)
    {
        var attr = property ? "property" : "name";
        var m = Regex.Match(html, $"<meta\\s+{attr}=\"{Regex.Escape(name)}\"\\s+content=\"(?<c>[^\"]*)\"", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(html, $"<meta\\s+content=\"(?<c>[^\"]*)\"\\s+{attr}=\"{Regex.Escape(name)}\"", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups["c"].Value).Trim() : null;
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Trim(string s)
    {
        s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (s.Length <= MaxQuoteLength) return s;
        var cut = s.LastIndexOf(". ", MaxQuoteLength, StringComparison.Ordinal);
        return cut > 80 ? s[..(cut + 1)] : s[..MaxQuoteLength] + "...";
    }

    private static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool ValidPackage(string id) =>
        id is { Length: > 2 and <= 255 } && Package().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Package();
}
