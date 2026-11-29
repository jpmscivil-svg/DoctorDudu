using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoctorDudu.Evidence.Fetch;

/// <param name="Query">Null: no query allowed. "package": exactly "?id=&lt;valid app id&gt;&amp;hl=en_GB".</param>
public sealed record AllowedSource(string Host, string PathPrefix, string Description, string? Query = null);

public sealed record GateResult(bool Allowed, string Reason)
{
    public static GateResult Ok(string why) => new(true, why);
    public static GateResult No(string why) => new(false, why);
}

/// <summary>Owner decision OD-5: curated, opt-in, off by default. The owner switches it on in the Investigate page.</summary>
public sealed class FetchSettings
{
    public bool Enabled { get; set; }
    public static FetchSettings Default => new() { Enabled = false };
}

/// <summary>
/// URL rules for the trusted-source fetcher (architecture 15 §6): HTTPS only, exact host, default port,
/// no user info, no IP literals, no query or fragment, no encoded or dot segments, exact pinned path prefix.
/// Every redirect hop is checked with the same rules.
/// </summary>
public sealed class UrlGate
{
    public const int MaxRedirects = 3;
    public const int MaxUrlLength = 2048;

    public string AllowlistVersion { get; }
    public IReadOnlyList<AllowedSource> Sources { get; }

    public UrlGate(string version, IReadOnlyList<AllowedSource> sources)
    {
        AllowlistVersion = version;
        Sources = sources;
        foreach (var s in sources)
        {
            if (s.Host != s.Host.ToLowerInvariant() || !s.PathPrefix.StartsWith('/'))
                throw new InvalidDataException($"Malformed allowlist entry {s.Host}{s.PathPrefix}.");
        }
    }

    public static UrlGate LoadEmbedded()
    {
        using var stream = typeof(UrlGate).Assembly.GetManifestResourceStream("DoctorDudu.Evidence.Fetch.allowlist.v1.json")
            ?? throw new InvalidDataException("Embedded allowlist missing.");
        var file = JsonSerializer.Deserialize<AllowlistFile>(stream) ?? throw new InvalidDataException("Empty allowlist.");
        return new UrlGate(file.Version, file.Sources.Select(s => new AllowedSource(s.Host, s.PathPrefix, s.Description, s.Query)).ToList());
    }

    public GateResult Check(string url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength) return GateResult.No("Missing or overlong URL.");
        if (url.Any(c => c <= 0x20 || c >= 0x7F || c == '\\')) return GateResult.No("URL contains spaces, control, non-ASCII or backslash characters.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return GateResult.No("Not an absolute URL.");
        if (uri.Scheme != Uri.UriSchemeHttps) return GateResult.No("Only HTTPS is allowed.");
        if (!string.IsNullOrEmpty(uri.UserInfo)) return GateResult.No("User information in URLs is not allowed.");
        if (!uri.IsDefaultPort) return GateResult.No("Only the default HTTPS port is allowed.");
        if (uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.Host, out _)) return GateResult.No("IP addresses are not allowed; a listed host name is required.");
        if (!string.IsNullOrEmpty(uri.Fragment) || url.Contains('#')) return GateResult.No("Fragments are not allowed.");

        // Inspect the path and query exactly as written, before any normalisation by Uri.
        var afterScheme = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var slash = afterScheme.IndexOf('/');
        var pathAndQuery = slash < 0 ? "/" : afterScheme[slash..];
        var q = pathAndQuery.IndexOf('?');
        var rawPath = q < 0 ? pathAndQuery : pathAndQuery[..q];
        var rawQuery = q < 0 ? null : pathAndQuery[(q + 1)..];
        if (rawPath.Contains('%')) return GateResult.No("Percent-encoded paths are not allowed.");
        if (rawPath.Split('/').Any(seg => seg is "." or "..")) return GateResult.No("Dot segments are not allowed.");
        if (rawPath.Contains("//", StringComparison.Ordinal)) return GateResult.No("Empty path segments are not allowed.");

        var host = uri.Host.ToLowerInvariant();
        foreach (var s in Sources)
        {
            if (s.Host != host) continue;
            var prefixIsFile = !s.PathPrefix.EndsWith('/');
            var match = prefixIsFile ? rawPath == s.PathPrefix : rawPath.StartsWith(s.PathPrefix, StringComparison.Ordinal);
            if (!match) continue;
            if (rawQuery is null && s.Query is null) return GateResult.Ok($"Allowed by: {s.Description}");
            if (rawQuery is not null && s.Query == "package" && PackageQuery(rawQuery)) return GateResult.Ok($"Allowed by: {s.Description}");
            return GateResult.No("Query strings are not allowed here, except one exact app-listing form.");
        }
        return GateResult.No("Not on the reviewed list of trusted sources.");
    }

    private static bool PackageQuery(string query)
    {
        const string suffix = "&hl=en_GB";
        if (!query.StartsWith("id=", StringComparison.Ordinal) || !query.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var id = query[3..^suffix.Length];
        return id.Length is > 2 and <= 255 && id[0] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
            && id.Contains('.') && id.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_')
            && !id.Contains("..", StringComparison.Ordinal) && !id.EndsWith('.');
    }

    public GateResult CheckRedirect(string from, string to, int hop)
    {
        if (hop > MaxRedirects) return GateResult.No("Too many redirects.");
        var origin = Check(from);
        if (!origin.Allowed) return GateResult.No("Redirect from a URL that was not allowed.");
        var target = Check(to);
        return target.Allowed ? GateResult.Ok("Redirect target is also a trusted source.") : GateResult.No("Redirect target refused: " + target.Reason);
    }

    private sealed record AllowlistFile(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("sources")] List<SourceDto> Sources);

    private sealed record SourceDto(
        [property: JsonPropertyName("host")] string Host,
        [property: JsonPropertyName("pathPrefix")] string PathPrefix,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("query")] string? Query = null);
}

/// <summary>
/// Resolved addresses must be public. This check must be applied to the address actually connected to
/// (not a separate pre-flight lookup) to resist DNS rebinding; that binding belongs to the future fetcher.
/// </summary>
public static class AddressGate
{
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 ||
                     (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                     (b[0] == 169 && b[1] == 254) ||
                     (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                     (b[0] == 192 && b[1] == 168) ||
                     (b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                     (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                     b[0] >= 224);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal) return false;
            var b = address.GetAddressBytes();
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // NAT64
            return true;
        }
        return false;
    }
}

public sealed record FetchedDocument(string Url, DateTimeOffset RetrievedAt, string Sha256, string Text);

public abstract record FetchResult
{
    public sealed record Disabled(string Reason) : FetchResult;
    public sealed record Refused(string Reason) : FetchResult;
    public sealed record Retrieved(FetchedDocument Document) : FetchResult;
    /// <summary>The source answered, but not with the page (e.g. 404: not listed).</summary>
    public sealed record NotFound(string Url, int Status) : FetchResult;
    /// <summary>Network problem, timeout, too large, or an unsupported reply.</summary>
    public sealed record Failed(string Url, string Reason) : FetchResult;
}

/// <summary>Fetches one reviewed public document. The model never calls this; only the owner's investigation does.</summary>
public interface IEvidenceFetcher
{
    Task<FetchResult> FetchAsync(string url, CancellationToken ct);
}

/// <summary>The only fetcher shipped in G1: it never touches the network.</summary>
public sealed class DisabledEvidenceFetcher(UrlGate gate) : IEvidenceFetcher
{
    public Task<FetchResult> FetchAsync(string url, CancellationToken ct)
    {
        var check = gate.Check(url);
        FetchResult result = check.Allowed
            ? new FetchResult.Disabled("Online research is switched off in this build. It would be allowed later: " + check.Reason)
            : new FetchResult.Refused(check.Reason);
        return Task.FromResult(result);
    }
}
