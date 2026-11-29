using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Evidence.Fetch;
using DoctorDudu.Simulation;

namespace DoctorDudu.Tests;

/// <summary>"Investigate all": research settles Investigate into Keep or a switch-off candidate, never weakening Keep or protection.</summary>
public static class BulkResearchTests
{
    private sealed class CountingFetcher(Dictionary<string, string> pages) : IEvidenceFetcher
    {
        public List<string> Asked { get; } = [];
        public Task<FetchResult> FetchAsync(string url, CancellationToken ct)
        {
            Asked.Add(url);
            return Task.FromResult<FetchResult>(pages.TryGetValue(url, out var t)
                ? new FetchResult.Retrieved(new FetchedDocument(url, DateTimeOffset.UnixEpoch, "x", t))
                : new FetchResult.NotFound(url, 404));
        }
    }

    private static ResearchReport Report(params ResearchFinding[] f) => new("a.b", DateTimeOffset.UnixEpoch, f, []);
    private static ResearchFinding F(ResearchSignal s, bool sameModel = false, string context = "c") => new("src", "MIT", "https://x", "quote text here", context, s, sameModel);
    private static PackageObservation Sys(bool system = true) => new("a.b", 0, EnabledState.Default, true, system, "1", 1, "t", DateTimeOffset.UnixEpoch);

    [Test("Research")]
    public static void Rules_turn_source_signals_into_keep_or_candidate_in_a_fixed_order()
    {
        SuggestedDecision? S(ResearchReport r, bool system = true) => ResearchAdvisor.Conclude(r, null, Sys(system)).Suggestion;
        Check.Equal(SuggestedDecision.Keep, S(Report(F(ResearchSignal.Protected), F(ResearchSignal.SwitchedOffOnThisModel, true))), "protected wins");
        Check.Equal(SuggestedDecision.Keep, S(Report(F(ResearchSignal.PersonalChoiceOnThisModel, true), F(ResearchSignal.LowRisk))), "feature loss beats low risk");
        Check.Equal(SuggestedDecision.Keep, S(Report(F(ResearchSignal.HighRisk))), "high risk");
        Check.Equal(SuggestedDecision.DisableCandidate, S(Report(F(ResearchSignal.SwitchedOffOnThisModel, true))), "tested on this model");
        Check.Equal(SuggestedDecision.Keep, S(Report(F(ResearchSignal.MediumRisk))), "medium risk");
        Check.Equal(SuggestedDecision.DisableCandidate, S(Report(F(ResearchSignal.LowRisk))), "general low risk");
        Check.Equal(EvidenceScope.Generic, ResearchAdvisor.Conclude(Report(F(ResearchSignal.LowRisk)), null, Sys()).Scope, "labelled general");
        Check.Equal(SuggestedDecision.Keep, S(Report(F(ResearchSignal.None, context: "Publisher's description")), system: false), "your own app: keep if you use it");
        Check.Equal(null, S(Report()), "nothing found stays unclear");
        Check.Equal(null, S(Report(F(ResearchSignal.None))), "information that decides nothing stays unclear");

        var protectedEntry = new CatalogueEntry("a.b", "x", "x", "x", RiskTier.Critical, true, [], [], []);
        Check.Equal(SuggestedDecision.Keep, ResearchAdvisor.Conclude(Report(F(ResearchSignal.LowRisk)), protectedEntry, Sys()).Suggestion, "catalogue protection is never overridden");
    }

    private const string TvSlim = "https://raw.githubusercontent.com/jolabs40/TVSlim/c7a7f468b74ea5e0e03ddb3be25db556494b869d/TVSlim/core/src/main/assets/catalogue.json";

    [Test("Research")]
    public static async Task Investigate_all_moves_unclear_apps_keeps_results_and_fetches_shared_files_once()
    {
        using var dir = new TempDir();
        var pages = new Dictionary<string, string>
        {
            [TvSlim] = """
                {"entrees":[
                  {"paquet":"com.demo.oem.remoteconfig","description":"Remote configuration pushes from the maker.","risque":"faible"},
                  {"paquet":"com.google.android.youtube.tv","description":"Official YouTube app.","risque":"moyen","effetDeBord":"Casting stops."},
                  {"paquet":"com.demo.oem.screensaver","description":"Should never weaken a catalogue candidate.","risque":"eleve"}
                ],"proteges":[]}
                """,
            [WebResearch.PlayUrl("com.example.demo.streamplayer")] = "<meta property=\"og:title\" content=\"Stream Player\"><meta name=\"description\" content=\"Plays your streams.\">",
        };
        var fetcher = new CountingFetcher(pages);
        var sources = DemoFleet.CreateSources(TimeProvider.System, out _);
        var path = dir.File("r.db");
        var ws = new Workspace(sources, path, TimeProvider.System, null, null, (_, _) => fetcher);
        var view = await ws.ScanAsync(sources[0].DeviceId, CancellationToken.None);
        SuggestedDecision Sug(DeviceView v, string p) => v.Apps.Single(a => a.PackageId == p).Recommendation.Suggestion;

        var investigateBefore = view.Apps.Count(a => a.Recommendation.Suggestion == SuggestedDecision.Investigate && a.Status == ObservationStatus.Observed);
        var screensaverBefore = Sug(view, "com.demo.oem.screensaver");
        Check.Equal(SuggestedDecision.Investigate, Sug(view, "com.demo.oem.remoteconfig"), "unclear before");

        var unchanged = await ws.ResearchAllAsync(view, ws.PlanResearch(view), null, CancellationToken.None);
        Check.Equal(0, fetcher.Asked.Count, "nothing fetched while online research is off");

        ws.FetchSettings.Enabled = true;
        var plan = ws.PlanResearch(view);
        Check.Equal(view, await ws.ResearchAllAsync(view, plan with { Targets = [.. plan.Targets, "com.not.confirmed"] }, null, CancellationToken.None), "an altered plan does nothing");
        Check.Equal(0, fetcher.Asked.Count, "nothing fetched for an altered plan");
        plan = ws.PlanResearch(view);
        view = await ws.ResearchAllAsync(view, plan, null, CancellationToken.None);
        Check.Equal(view.Device, (await ws.ResearchAllAsync(view, plan, null, CancellationToken.None)).Device, "used once only");
        Check.Equal(1, fetcher.Asked.Count(u => u == TvSlim), "shared catalogue fetched once for the whole run");
        Check.Equal(investigateBefore, fetcher.Asked.Count(u => u.StartsWith("https://play.google.com/", StringComparison.Ordinal)), "one listing per app, and only the confirmed ones");
        Check.True(fetcher.Asked.Where(u => u.StartsWith("https://play.google.com/", StringComparison.Ordinal)).All(u => plan.Targets.Any(t => u.Contains(t, StringComparison.Ordinal))), "exactly the plan's apps");

        Check.Equal(SuggestedDecision.DisableCandidate, Sug(view, "com.demo.oem.remoteconfig"), "low risk -> candidate");
        Check.Contains("from research", view.Apps.Single(a => a.PackageId == "com.demo.oem.remoteconfig").Recommendation.Headline);
        // After a firmware update the same research is stale: kept on record, never used (DD-097).
        var updated = ws.Refresh(view with { Device = view.Device with { Firmware = view.Device.Firmware with { BuildFingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0099:user/release-keys" } } });
        Check.Equal(SuggestedDecision.Investigate, Sug(updated, "com.demo.oem.remoteconfig"), "stale research moves nothing");
        Check.Equal(SuggestedDecision.Keep, Sug(view, "com.example.demo.streamplayer"), "your own app -> keep if you use it");
        Check.Equal("Stream Player", view.Apps.Single(a => a.PackageId == "com.example.demo.streamplayer").DisplayName, "named from its listing");
        Check.Equal(screensaverBefore, Sug(view, "com.demo.oem.screensaver"), "research never changes a settled suggestion");
        Check.Equal(SuggestedDecision.Keep, Sug(view, "com.demo.oem.updater"), "protected stays protected");
        ws.Dispose();

        using var reopened = new Workspace(sources, path, TimeProvider.System, null, null, (_, _) => fetcher);
        var again = await reopened.ScanAsync(sources[0].DeviceId, CancellationToken.None);
        Check.Equal(SuggestedDecision.DisableCandidate, Sug(again, "com.demo.oem.remoteconfig"), "research kept across restarts");
        Check.True(again.Apps.Single(a => a.PackageId == "com.demo.oem.remoteconfig").Research is { Findings.Count: > 0 }, "quotes kept");
    }
}
