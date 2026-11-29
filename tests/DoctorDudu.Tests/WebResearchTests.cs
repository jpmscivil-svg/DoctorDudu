using System.Net;
using System.Text;
using DoctorDudu.Evidence.Fetch;
using DoctorDudu.Evidence.Web;

namespace DoctorDudu.Tests;

/// <summary>Online research ("Look it up"): reviewed sources only, exact quotes, nothing about the box leaves the PC.</summary>
public static class WebResearchTests
{
    private const string Pkg = "tv.alphonso.alphonso_eula";
    private static readonly UrlGate Gate = UrlGate.LoadEmbedded();

    private sealed class MapFetcher(Dictionary<string, FetchResult> map) : IEvidenceFetcher
    {
        public List<string> Asked { get; } = [];
        public Task<FetchResult> FetchAsync(string url, CancellationToken ct)
        {
            Asked.Add(url);
            var gate = Gate.Check(url);
            if (!gate.Allowed) return Task.FromResult<FetchResult>(new FetchResult.Refused(gate.Reason));
            return Task.FromResult(map.TryGetValue(url, out var r) ? r : new FetchResult.NotFound(url, 404));
        }
    }

    private static FetchResult Doc(string url, string text) => new FetchResult.Retrieved(new FetchedDocument(url, DateTimeOffset.UnixEpoch, "x", text));

    [Test("Web")]
    public static void Google_play_listing_allows_exactly_one_query_form()
    {
        Check.True(Gate.Check(WebResearch.PlayUrl(Pkg)).Allowed, "the app listing");
        foreach (var bad in new[]
        {
            $"https://play.google.com/store/apps/details?id={Pkg}",
            $"https://play.google.com/store/apps/details?id={Pkg}&hl=en_GB&gl=US",
            $"https://play.google.com/store/apps/details?hl=en_GB&id={Pkg}",
            "https://play.google.com/store/apps/details?id=a..b&hl=en_GB",
            "https://play.google.com/store/apps/details?id=a/b.c&hl=en_GB",
            "https://play.google.com/store/apps/details?id=a%2Eb&hl=en_GB",
            "https://play.google.com/store/apps/details?id=&hl=en_GB",
            "https://play.google.com/store/search?q=alphonso",
            $"https://developer.android.com/reference/?id={Pkg}&hl=en_GB",
            $"https://play.google.com/store/apps/details?id={Pkg}&hl=en_GB#x",
        })
            Check.False(Gate.Check(bad).Allowed, bad);
    }

    [Test("Web")]
    public static void Only_the_app_id_is_sent_and_the_box_model_only_picks_pinned_files()
    {
        var urls = WebResearch.PlannedUrls(Pkg, "MIBOX4");
        Check.True(urls.All(u => Gate.Check(u).Allowed), "every planned URL is on the reviewed list");
        Check.True(urls.All(u => !u.Contains("MIBOX4", StringComparison.OrdinalIgnoreCase) && !u.Contains("oneday", StringComparison.Ordinal)), "model never sent");
        Check.Equal(4, urls.Count, "TV Slim, two CleanYourTV files for this model, Google Play");
        Check.Equal(2, WebResearch.PlannedUrls(Pkg, "SOME-OTHER-MODEL").Count, "no device files for an unknown model");
    }

    [Test("Web")]
    public static async Task Findings_are_short_exact_quotes_from_each_source()
    {
        var urls = WebResearch.PlannedUrls(Pkg, "MIBOX4");
        var tvslim = "{\"entrees\":[{\"paquet\":\"" + Pkg + "\",\"description\":\"Ad tracking that reads \\\"usage\\\" stats.\",\"effetDeBord\":\"\"}," +
                     "{\"paquet\":\"other.app\",\"description\":\"Other.\"}],\"proteges\":[]}";
        var list = "# Xiaomi + Google telemetry and ad tracking\ncom.miui.tv.analytics   # Mi analytics\n" + Pkg + "   # Alphonso ad tracking, reads app usage stats\n" +
                   "tv.alphonso.alphonso_eula_extra # must not match\n";
        var notes = "## Fourth unit\n- Already half done: the analytics, Alphonso (" + Pkg + ") and update-service lines.\n";
        var play = "<html><head><meta property=\"og:title\" content=\"Alphonso &amp; Friends\"><meta name=\"description\" content=\"Viewing &quot;insights&quot; for TVs.\"></head></html>";
        var fetcher = new MapFetcher(new()
        {
            [urls[0]] = Doc(urls[0], tvslim),
            [urls[1]] = Doc(urls[1], list),
            [urls[2]] = Doc(urls[2], notes),
            [urls[3]] = Doc(urls[3], play),
        });
        var report = await WebResearch.RunAsync(fetcher, Pkg, "MIBOX4", TimeProvider.System, CancellationToken.None);

        Check.Equal("Ad tracking that reads \"usage\" stats.", report.Findings.Single(f => f.Source == "TV Slim catalogue").Quote);
        var cyt = report.Findings.Where(f => f.Source.StartsWith("CleanYourTV", StringComparison.Ordinal)).ToList();
        Check.Equal(2, cyt.Count, "one line per file; the look-alike id does not match");
        Check.Contains("Section: Xiaomi + Google telemetry and ad tracking", cyt[0].Context);
        Check.Contains("Alphonso & Friends", string.Join("|", report.Findings.Select(f => f.Quote)));
        Check.Contains("Viewing \"insights\" for TVs.", string.Join("|", report.Findings.Select(f => f.Quote)));
        Check.True(report.Findings.All(f => f.Quote.Length <= WebResearch.MaxQuoteLength + 3), "short quotes");
        Check.True(report.Sources.All(s => s.Outcome.Contains("mention", StringComparison.Ordinal)), "each source reported");
        Check.True(report.Findings.All(f => f.Licence.Length > 0), "licence shown");
    }

    [Test("Web")]
    public static async Task Missing_and_unreachable_sources_are_reported_not_hidden()
    {
        var fetcher = new MapFetcher([]);
        var report = await WebResearch.RunAsync(fetcher, "com.example.nothing", null, TimeProvider.System, CancellationToken.None);
        Check.Equal(0, report.Findings.Count);
        Check.True(report.Sources.All(s => s.Outcome == "Not listed"), "every source says so");
        await Check.ThrowsAsync<ArgumentException>(() => WebResearch.RunAsync(fetcher, "bad id; rm", null, TimeProvider.System, CancellationToken.None));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.OriginalString);
            Check.True(request.Headers.Authorization is null && !request.Headers.Contains("Cookie"), "no credentials or cookies");
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Text(string body, string type = "text/html") =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) { Headers = { ContentType = new(type) } } };

    [Test("Web")]
    public static async Task The_fetcher_is_off_until_switched_on_and_rechecks_every_redirect()
    {
        var settings = new FetchSettings();
        var handler = new FakeHandler(r => r.RequestUri!.Host == "play.google.com"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example.com/steal") } }
            : Text("ok"));
        using var fetcher = new HttpEvidenceFetcher(Gate, settings, TimeProvider.System, handler);

        Check.True(await fetcher.FetchAsync(WebResearch.PlayUrl(Pkg), CancellationToken.None) is FetchResult.Disabled, "off by default");
        Check.Equal(0, handler.Requests.Count, "nothing sent while off");

        settings.Enabled = true;
        Check.True(await fetcher.FetchAsync("https://example.com/", CancellationToken.None) is FetchResult.Refused, "unlisted host refused before sending");
        Check.Equal(0, handler.Requests.Count, "still nothing sent");
        var redirected = await fetcher.FetchAsync(WebResearch.PlayUrl(Pkg), CancellationToken.None);
        Check.True(redirected is FetchResult.Refused, "redirect to an unlisted host refused");
        Check.Equal(1, handler.Requests.Count, "the unlisted redirect target was never requested");
    }

    [Test("Web")]
    public static async Task Not_listed_binary_and_oversized_replies_are_not_read_as_text()
    {
        var settings = new FetchSettings { Enabled = true };
        var url = WebResearch.PlayUrl(Pkg);
        async Task<FetchResult> With(HttpResponseMessage response)
        {
            using var f = new HttpEvidenceFetcher(Gate, settings, TimeProvider.System, new FakeHandler(_ => response));
            return await f.FetchAsync(url, CancellationToken.None);
        }
        Check.True(await With(new HttpResponseMessage(HttpStatusCode.NotFound)) is FetchResult.NotFound { Status: 404 }, "404");
        Check.True(await With(Text("x", "application/octet-stream")) is FetchResult.Failed, "binary refused");
        Check.True(await With(Text(new string('a', HttpEvidenceFetcher.MaxBytes + 10))) is FetchResult.Failed, "oversized refused");
        Check.True(await With(Text("<html>fine</html>")) is FetchResult.Retrieved, "a normal page is read");
    }
}
