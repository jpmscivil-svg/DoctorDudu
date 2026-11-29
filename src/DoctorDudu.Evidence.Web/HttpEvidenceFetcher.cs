using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Evidence.Web;

/// <summary>
/// The only internet code in Doctor Dudu. Fetches one reviewed public page when the owner presses "Look it up"
/// and online research is switched on. HTTPS to listed sources only; redirects are followed by hand and each hop
/// is re-checked; every address actually connected to must be public (resists DNS rebinding); no cookies, no
/// proxy, no credentials; text replies only, capped in size and time. It never sends anything about the box.
/// </summary>
public sealed class HttpEvidenceFetcher : IEvidenceFetcher, IDisposable
{
    public const int MaxBytes = 4 * 1024 * 1024;
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private readonly UrlGate _gate;
    private readonly FetchSettings _settings;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;

    public HttpEvidenceFetcher(UrlGate gate, FetchSettings settings, TimeProvider clock)
        : this(gate, settings, clock, CreateHandler()) { }

    internal HttpEvidenceFetcher(UrlGate gate, FetchSettings settings, TimeProvider clock, HttpMessageHandler handler)
    {
        _gate = gate;
        _settings = settings;
        _clock = clock;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DoctorDudu/1.0 (+evidence lookup)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/json,text/plain;q=0.9");
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectTimeout = TimeSpan.FromSeconds(8),
        ConnectCallback = ConnectPublicOnlyAsync,
    };

    /// <summary>Resolves the host and connects only to a public address; the check applies to the address actually used.</summary>
    internal static async ValueTask<Stream> ConnectPublicOnlyAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        var target = addresses.FirstOrDefault(AddressGate.IsPublic)
            ?? throw new HttpRequestException("The source resolved only to private or reserved addresses.");
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<FetchResult> FetchAsync(string url, CancellationToken ct)
    {
        if (!_settings.Enabled) return new FetchResult.Disabled("Online research is off.");
        var check = _gate.Check(url);
        if (!check.Allowed) return new FetchResult.Refused(check.Reason);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var current = url;
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    var location = response.Headers.Location;
                    if (location is null) return new FetchResult.Failed(url, "Redirect without a destination.");
                    var next = (location.IsAbsoluteUri ? location : new Uri(new Uri(current), location)).OriginalString;
                    var hopCheck = _gate.CheckRedirect(current, next, hop + 1);
                    if (!hopCheck.Allowed) return new FetchResult.Refused(hopCheck.Reason);
                    current = next;
                    continue;
                }
                if (status != 200) return new FetchResult.NotFound(current, status);
                var type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (type is not ("text/html" or "application/json" or "text/plain"))
                    return new FetchResult.Failed(current, $"Unsupported reply type \"{type}\".");
                if (response.Content.Headers.ContentLength > MaxBytes) return new FetchResult.Failed(current, "The page is too large.");

                var bytes = await ReadCappedAsync(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false), deadline.Token).ConfigureAwait(false);
                if (bytes is null) return new FetchResult.Failed(current, "The page is too large.");
                var text = Encoding.UTF8.GetString(bytes);
                return new FetchResult.Retrieved(new FetchedDocument(current, _clock.GetUtcNow(), Convert.ToHexStringLower(SHA256.HashData(bytes)), text));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FetchResult.Failed(current, "Timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new FetchResult.Failed(current, ex.Message);
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(Stream body, CancellationToken ct)
    {
        await using (body.ConfigureAwait(false))
        {
            var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            while (true)
            {
                var n = await body.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (n == 0) return buffer.ToArray();
                if (buffer.Length + n > MaxBytes) return null;
                buffer.Write(chunk, 0, n);
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
