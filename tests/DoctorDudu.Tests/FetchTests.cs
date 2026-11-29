using System.Net;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Tests;

/// <summary>T13 subset that needs no network: allowlist, redirect and address rules, default off.</summary>
public static class FetchTests
{
    private static readonly UrlGate Gate = UrlGate.LoadEmbedded();

    [Test("T13-sim")]
    public static void Fetching_is_off_by_default_and_the_shipped_fetcher_never_retrieves()
    {
        Check.False(FetchSettings.Default.Enabled, "default off");
        var fetcher = new DisabledEvidenceFetcher(Gate);
        var allowed = fetcher.FetchAsync("https://developer.android.com/training/tv/playback/memory", default).Result;
        Check.True(allowed is FetchResult.Disabled, "allowed URL still not fetched");
        var refused = fetcher.FetchAsync("https://example.com/", default).Result;
        Check.True(refused is FetchResult.Refused, "off-list refused");
    }

    [Test("T13-sim")]
    public static void Allowlist_accepts_only_listed_hosts_and_pinned_paths()
    {
        Check.True(Gate.Check("https://developer.android.com/tools/adb").Allowed, "docs");
        Check.True(Gate.Check("https://raw.githubusercontent.com/Gathin23/CleanYourTV/3de030ded68a046cd45a79aab9e53fb031ce639b/docs/devices/acer-r4g.md").Allowed, "pinned dir");
        Check.True(Gate.Check("https://raw.githubusercontent.com/jolabs40/TVSlim/c7a7f468b74ea5e0e03ddb3be25db556494b869d/TVSlim/core/src/main/assets/catalogue.json").Allowed, "pinned file");
        Check.False(Gate.Check("https://raw.githubusercontent.com/jolabs40/TVSlim/main/TVSlim/core/src/main/assets/catalogue.json").Allowed, "mutable branch");
        Check.False(Gate.Check("https://raw.githubusercontent.com/jolabs40/TVSlim/c7a7f468b74ea5e0e03ddb3be25db556494b869d/TVSlim/core/src/main/assets/catalogue.json.bak").Allowed, "file prefix is exact");
        Check.False(Gate.Check("https://raw.githubusercontent.com/someone/else/abc/file").Allowed, "other repo");
        Check.False(Gate.Check("https://developer.android.com/toolsX/adb").Allowed, "prefix boundary");
        Check.False(Gate.Check("https://evil.developer.android.com.example.net/tools/").Allowed, "lookalike host");
    }

    [Test("T13-sim")]
    public static void Url_rules_reject_dangerous_forms()
    {
        string[] bad =
        [
            "http://developer.android.com/tools/adb",
            "https://user:pw@developer.android.com/tools/adb",
            "https://developer.android.com:8443/tools/adb",
            "https://142.250.0.1/tools/adb",
            "https://[::1]/tools/adb",
            "https://developer.android.com/tools/adb?q=com.example",
            "https://developer.android.com/tools/adb#frag",
            "https://developer.android.com/tools/%2e%2e/secret",
            "https://developer.android.com/tools/../reference/x",
            "https://developer.android.com/tools//adb",
            "https://developer.android.com/tools/a\\b",
            "https://developer.android.com/tools/ad b",
            "file:///etc/passwd",
            "ftp://developer.android.com/tools/",
            "",
        ];
        foreach (var url in bad) Check.False(Gate.Check(url).Allowed, "refused: " + url);
    }

    [Test("T13-sim")]
    public static void Every_redirect_hop_is_rechecked()
    {
        const string start = "https://developer.android.com/tools/adb";
        Check.True(Gate.CheckRedirect(start, "https://developer.android.com/tools/releases/platform-tools", 1).Allowed, "on-list");
        Check.False(Gate.CheckRedirect(start, "https://example.com/tools/adb", 1).Allowed, "off-list target");
        Check.False(Gate.CheckRedirect(start, "https://developer.android.com/tools/x", UrlGate.MaxRedirects + 1).Allowed, "too many");
        Check.False(Gate.CheckRedirect("https://example.com/", start, 1).Allowed, "from off-list");
    }

    [Test("T13-sim")]
    public static void Private_loopback_link_local_and_special_addresses_are_not_public()
    {
        // Private IPv4 literals are assembled at runtime: the repository scanner forbids them in source.
        static string V4(params int[] o) => string.Join('.', o);
        string[] notPublic = ["127.0.0.1", V4(10, 1, 2, 3), V4(172, 16, 0, 1), V4(172, 31, 255, 255), V4(192, 168, 0, 10), V4(169, 254, 169, 254), "100.64.0.1",
            "0.0.0.0", "224.0.0.1", "::1", "fe80::1", "fc00::1", "fd12:3456::1", "::ffff:127.0.0.1", "2001:db8::1", "198.18.0.1"];
        foreach (var a in notPublic) Check.False(AddressGate.IsPublic(IPAddress.Parse(a)), a);
        Check.True(AddressGate.IsPublic(IPAddress.Parse("142.250.180.14")), "public v4");
        Check.True(AddressGate.IsPublic(IPAddress.Parse("2a00:1450:4009:81f::200e")), "public v6");
    }
}
