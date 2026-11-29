using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoctorDudu.Application;

namespace DoctorDudu.Transport.WebOS;

/// <summary>A text-message connection to the TV (a WebSocket in real use; in memory in tests).</summary>
public interface IWebOsChannel : IAsyncDisposable
{
    bool Encrypted { get; }
    /// <summary>SHA-256 of the TV's TLS certificate on an encrypted connection; null on plain ws.</summary>
    string? CertificateSha256 { get; }
    Task SendAsync(string message, CancellationToken ct);
    /// <summary>The next message, or null when the TV closed the connection.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
}

/// <summary>What Doctor Dudu remembers about a paired TV: the key the TV issued, and its certificate (pinned on first pairing).</summary>
/// <param name="RecordId">A random id for this TV's checklist, created with the pairing and bound to its full certificate pin (DD-112).</param>
public sealed record WebOsPairing(string ClientKey, string? CertificateSha256, string? RecordId = null);

public interface IWebOsPairingStore
{
    WebOsPairing? Load(string address);
    void Save(string address, WebOsPairing pairing);
    /// <summary>The addresses whose pairing has this certificate pin (to spot one certificate at two addresses, DD-112).</summary>
    IReadOnlyList<string> AddressesWithPin(string pin);
}

/// <summary>Opens the connection: wss on 3001 first (pinned certificate), plain ws on 3000 only for older TVs never paired over wss.</summary>
public interface IWebOsChannelFactory
{
    Task<IWebOsChannel> OpenAsync(string address, string? pinnedCertificate, CancellationToken ct);
}


public sealed class WebOsConnector(IWebOsChannelFactory channels, IWebOsPairingStore pairings, Action<string, string>? saveRaw = null) : ILgTvConnector
{
    private readonly List<string> _trace = [];
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(90);
    private const int MaxMessage = 4 * 1024 * 1024;

    public async Task<LgTvReport> ReadAsync(string address, IProgress<string>? progress, CancellationToken ct)
    {
        _trace.Clear();
        try
        {
            return await ReadCoreAsync(address, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            throw new LgTvConnectionException("The connection to the TV dropped (" + ex.Message + "). Try again; if it keeps happening, restart the TV.");
        }
        finally
        {
            saveRaw?.Invoke("lg-trace", string.Join("\n", _trace));
        }
    }

    private async Task<LgTvReport> ReadCoreAsync(string address, IProgress<string>? progress, CancellationToken ct)
    {
        if (!WebOsProtocol.IsHomeNetworkAddress(address, out _))
            throw new LgTvConnectionException("Doctor Dudu only connects to TVs on your home network (a private address like the one in the TV's Network settings).");
        var problems = new List<string>();
        progress?.Report("Connecting to the TV...");
        await using var ch = await OpenAsync(address, ct).ConfigureAwait(false);
        var n = 0;
        string Id() => "dd" + (++n).ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Hello: the TV says which webOS it runs (no pairing needed).
        var hello = await AskAsync(ch, Id(), WebOsProtocol.Hello, TimeSpan.FromSeconds(4), ct, quiet: true).ConfigureAwait(false);
        Raw("hello", hello);
        string? webOs = WebOsParsers.Str(hello?["payload"], "deviceOSReleaseVersion");

        // Newer firmware answers system info only before registering.
        JsonNode? system = await AskAsync(ch, Id(), id => WebOsProtocol.Request(id, WebOsProtocol.SystemInfo), TimeSpan.FromSeconds(4), ct, quiet: true).ConfigureAwait(false);
        if (Type(system) != "response") system = null;
        Raw("system-info-before-pairing", system);

        await RegisterAsync(ch, address, Id(), progress, ct).ConfigureAwait(false);
        progress?.Report("Reading the TV...");

        system ??= await RequestAsync(ch, Id(), WebOsProtocol.SystemInfo, problems, "model", ct).ConfigureAwait(false);
        Raw("system-info", system);
        var software = await RequestAsync(ch, Id(), WebOsProtocol.SoftwareInfo, problems, "firmware version", ct).ConfigureAwait(false);
        Raw("software-info", software);
        var apps = await RequestAsync(ch, Id(), WebOsProtocol.ListApps, problems, "app list", ct).ConfigureAwait(false);
        Raw("apps", apps);
        var fg = await RequestAsync(ch, Id(), WebOsProtocol.ForegroundApp, problems, "app on screen", ct).ConfigureAwait(false);

        var sp = software?["payload"];
        webOs ??= WebOsParsers.Str(sp, "product_name");
        return new LgTvReport(address, WebOsParsers.Str(system?["payload"], "modelName"), webOs, WebOsParsers.Firmware(sp),
            WebOsParsers.Str(sp, "country"), WebOsParsers.Apps(apps?["payload"]), WebOsParsers.Str(fg?["payload"], "appId"),
            ch.Encrypted, problems, DateTimeOffset.Now);
    }

    public Task<string> OpenSoftwareUpdateAsync(string address, CancellationToken ct) => OpenAppAsync(address, WebOsProtocol.SoftwareUpdateAppId, "Software Update", ct);

    /// <summary>
    /// The TV's record key (DD-094/112): a random id created when it was paired and kept with its full certificate pin.
    /// Null (nothing kept) before pairing, if the pairing store cannot be read, or if the same certificate is paired at
    /// more than one address (it could be two TVs sharing a certificate, or a copy). Never the address.
    /// </summary>
    public string? RecordKey(string address)
    {
        try
        {
            if (pairings.Load(address) is not { CertificateSha256: { Length: 64 } pin, RecordId: { Length: 32 } id }) return null;
            return pairings.AddressesWithPin(pin).Count == 1 ? "tv-" + id : null;
        }
        catch (LgTvConnectionException)
        {
            return null;
        }
    }

    public Task<string> OpenSettingsAsync(string address, CancellationToken ct) => OpenAppAsync(address, WebOsProtocol.SettingsAppId, "Settings", ct);

    private async Task<string> OpenAppAsync(string address, string appId, string name, CancellationToken ct)
    {
        if (!WebOsProtocol.IsHomeNetworkAddress(address, out _)) return "Not a home-network address.";
        try
        {
            // Only a TV already paired with a pinned certificate: a launch never pairs, and never goes to an unverified TV (DD-073).
            if (pairings.Load(address) is not { CertificateSha256: not null }) return "Read the TV first, so Doctor Dudu knows it is your TV.";
            return await OpenAppCoreAsync(address, appId, name, ct).ConfigureAwait(false);
        }
        catch (LgTvConnectionException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return "The connection to the TV dropped. Nothing else was sent. Look at the TV.";
        }
    }

    private async Task<string> OpenAppCoreAsync(string address, string appId, string name, CancellationToken ct)
    {
        await using var ch = await OpenAsync(address, ct).ConfigureAwait(false);
        await RegisterAsync(ch, address, "dd1", null, ct, allowPrompt: false).ConfigureAwait(false);
        var r = await AskAsync(ch, "dd2", id => WebOsProtocol.Request(id, WebOsProtocol.Launch, appId), ReplyTimeout, ct, quiet: true).ConfigureAwait(false);
        if (r is null) return $"Doctor Dudu could not confirm whether {name} opened. Look at the TV; nothing else was sent.";
        return Type(r) == "response" && WebOsParsers.Bool(r["payload"], "returnValue")
            ? $"The TV accepted the request to open {name} (look at the TV)."
            : $"The TV did not open {name}" + (WebOsParsers.Str(r, "error") is { } e ? $" ({e})." : ".") + " Use the Settings button on the remote.";
    }

    private async Task<IWebOsChannel> OpenAsync(string address, CancellationToken ct)
    {
        try
        {
            return await channels.OpenAsync(address, pairings.Load(address)?.CertificateSha256, ct).ConfigureAwait(false);
        }
        catch (TvCertificateChangedException ex)
        {
            throw new LgTvConnectionException(ex.Message);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            throw new LgTvConnectionException("Could not reach the TV. Check that it is on, on the same network, and that \"LG Connect Apps\" (or \"TV On With Mobile\") is switched on in its settings.");
        }
    }

    private async Task RegisterAsync(IWebOsChannel ch, string address, string id, IProgress<string>? progress, CancellationToken ct, bool allowPrompt = true)
    {
        var known = pairings.Load(address);
        await ch.SendAsync(WebOsProtocol.Register(id, known?.ClientKey), ct).ConfigureAwait(false);
        var first = await WaitAsync(ch, id, ReplyTimeout, ct).ConfigureAwait(false)
            ?? throw new LgTvConnectionException("The TV did not answer the pairing request.");
        var reply = first;
        if (Type(first) == "response" && WebOsParsers.Str(first["payload"], "pairingType") == "PROMPT")
        {
            if (!allowPrompt)
                throw new LgTvConnectionException("The TV asked to pair again, so Doctor Dudu did not open anything. Choose Decline on the TV, then use Read TV.");
            progress?.Report("Look at the TV: it is asking whether to allow Doctor Dudu. Choose Accept (or Allow) with the remote.");
            reply = await WaitAsync(ch, id, PairingTimeout, ct).ConfigureAwait(false)
                ?? throw new LgTvConnectionException("No answer on the TV within 90 seconds. Try again and choose Accept on the TV.");
        }
        if (Type(reply) == "error")
            throw new LgTvConnectionException("The TV refused the connection" + (WebOsParsers.Str(reply, "error") is { } e ? $" ({e})." : ".") + " If you chose Decline, try again and choose Accept.");
        if (Type(reply) != "registered" || WebOsParsers.Str(reply["payload"], "client-key") is not { } key)
            throw new LgTvConnectionException("The TV did not complete pairing.");
        var pin = ch.CertificateSha256 ?? known?.CertificateSha256;
        // The record id belongs to this pairing and pin; a new pairing (or a pin it did not have) gets a new one, never an old record.
        var recordId = known is { RecordId: { Length: 32 } old } && known.CertificateSha256 == pin ? old : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        if (known is null || known.ClientKey != key || known.CertificateSha256 != pin || known.RecordId != recordId) pairings.Save(address, new WebOsPairing(key, pin, recordId));
    }

    private async Task<JsonNode?> RequestAsync(IWebOsChannel ch, string id, string uri, List<string> problems, string what, CancellationToken ct)
    {
        await ch.SendAsync(WebOsProtocol.Request(id, uri), ct).ConfigureAwait(false);
        var r = await WaitAsync(ch, id, ReplyTimeout, ct).ConfigureAwait(false);
        if (r is null) { problems.Add($"The TV did not answer when asked for its {what}."); return null; }
        if (Type(r) == "error" || !WebOsParsers.Bool(r["payload"], "returnValue"))
        {
            problems.Add($"The TV would not give its {what}" + (WebOsParsers.Str(r, "error") is { } e ? $" ({e})." : "."));
            return null;
        }
        return r;
    }

    private async Task<JsonNode?> AskAsync(IWebOsChannel ch, string id, Func<string, string> build, TimeSpan timeout, CancellationToken ct, bool quiet)
    {
        var message = build(id);
        await ch.SendAsync(message, ct).ConfigureAwait(false);
        return await WaitAsync(ch, id, timeout, ct, expectHello: message.Contains("\"type\":\"hello\"", StringComparison.Ordinal)).ConfigureAwait(false);
    }

    /// <summary>Reads messages until the reply with this id (others, such as status pushes, are skipped).</summary>
    private async Task<JsonNode?> WaitAsync(IWebOsChannel ch, string id, TimeSpan timeout, CancellationToken ct, bool expectHello = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var text = await ch.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (text is null) return null;
                if (text.Length > MaxMessage) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(text); }
                catch (JsonException) { continue; }
                // Only JSON objects are messages; arrays or bare values are skipped, never indexed (DD-074).
                if (node is not JsonObject) continue;
                if (_trace.Count < MaxTrace) _trace.Add($"{DateTimeOffset.Now:HH:mm:ss} waiting {id}: got type={Type(node)} id={(node["id"] is JsonValue iv && iv.TryGetValue<string>(out var ids) ? ids : "-")}");
                if (node?["id"] is JsonValue v && v.TryGetValue<string>(out var got) && got == id) return node;
                // The TV answers "hello" without echoing the id.
                if (expectHello && Type(node) == "hello") return node;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private const int MaxTrace = 200;

    private static string? Type(JsonNode? n) => n is JsonObject o && o["type"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private void Raw(string name, JsonNode? node)
    {
        if (saveRaw is not null && node is not null) saveRaw("lg-" + name, WebOsProtocol.Scrub(node.ToJsonString()));
    }
}

/// <summary>A real WebSocket to the TV. TLS uses the TV's own self-signed certificate, pinned the first time it pairs.</summary>
public sealed class WebSocketChannel : IWebOsChannel
{
    private readonly WebSocket _ws;
    /// <summary>At most this many unread messages wait; a TV that floods simply waits for Doctor Dudu (DD-074).</summary>
    public const int InboxLimit = 256;
    /// <summary>Total bytes one connection may deliver before Doctor Dudu closes it.</summary>
    public const long SessionByteLimit = 32L * 1024 * 1024;

    private readonly System.Threading.Channels.Channel<string?> _inbox = System.Threading.Channels.Channel.CreateBounded<string?>(
        new System.Threading.Channels.BoundedChannelOptions(InboxLimit) { FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = true });
    private long _received;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;

    private WebSocketChannel(WebSocket ws, bool encrypted, string? cert)
    {
        _ws = ws;
        Encrypted = encrypted;
        CertificateSha256 = cert;
        _reader = Task.Run(ReadLoopAsync);
    }

    public bool Encrypted { get; }
    public string? CertificateSha256 { get; }

    /// <summary>Tests: the same channel over any WebSocket (an in-memory pair), to qualify flooding and shutdown (DD-095).</summary>
    internal static WebSocketChannel Over(WebSocket ws) => new(ws, true, null);

    /// <summary>Messages waiting to be read (bounded by <see cref="InboxLimit"/>).</summary>
    internal int Waiting => _inbox.Reader.Count;

    public static async Task<WebSocketChannel> ConnectAsync(Uri uri, string? pinned, CancellationToken ct)
    {
        string? seen = null;
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        if (uri.Scheme == "wss")
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                seen = Convert.ToHexStringLower(SHA256.HashData(cert.GetRawCertData()));
                return pinned is null || CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(seen), Encoding.ASCII.GetBytes(pinned));
            };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            ws.Dispose();
            if (pinned is not null && seen is not null && seen != pinned)
                throw new TvCertificateChangedException("The TV's certificate changed since it was paired, so Doctor Dudu did not connect. If the TV was reset or replaced, forget it and pair again.");
            throw;
        }
        return new WebSocketChannel(ws, uri.Scheme == "wss", seen);
    }

    /// <summary>The only place that receives from the socket. Waiting callers read the inbox, so a timeout never aborts the connection.</summary>
    private async Task ReadLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, r.Count);
                    _received += r.Count;
                    if (ms.Length > 4 * 1024 * 1024 || _received > SessionByteLimit) return;
                } while (!r.EndOfMessage);
                await _inbox.Writer.WriteAsync(Encoding.UTF8.GetString(ms.ToArray()), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _inbox.Writer.TryWrite(null);
            _inbox.Writer.TryComplete();
        }
    }

    public async Task SendAsync(string message, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open) throw new IOException("The TV closed the connection.");
        await _ws.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            return await _inbox.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException) { }
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await _reader.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _ws.Dispose();
        _stop.Dispose();
    }
}

public sealed class TvCertificateChangedException(string message) : Exception(message);

/// <summary>
/// wss://TV:3001 only. Plain ws://TV:3000 (older webOS, readable by anyone on the network) is used only for an
/// address the owner has explicitly allowed it for (DD-073); never as a silent fallback.
/// </summary>
public sealed class WebSocketChannelFactory(Func<string, bool>? plainAllowed = null) : IWebOsChannelFactory
{
    public async Task<IWebOsChannel> OpenAsync(string address, string? pinnedCertificate, CancellationToken ct)
    {
        try
        {
            return await WebSocketChannel.ConnectAsync(new Uri($"wss://{address}:3001"), pinnedCertificate, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (pinnedCertificate is null && plainAllowed?.Invoke(address) == true && ex is WebSocketException or IOException or System.Net.Sockets.SocketException)
        {
            return await WebSocketChannel.ConnectAsync(new Uri($"ws://{address}:3000"), null, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Pairings kept in a small JSON file next to the medical record (never in the repository).</summary>
/// <remarks>
/// With <paramref name="protect"/>/<paramref name="unprotect"/> (Windows DPAPI for this user, from the desktop app) the
/// TV's client key is stored only as an OS-protected blob; an older plain key is protected on its next save (DD-094).
/// </remarks>
public sealed class FilePairingStore(string path, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null) : IWebOsPairingStore
{
    private readonly object _gate = new();
    private const string Protected = "dpapi:";

    public WebOsPairing? Load(string address)
    {
        lock (_gate)
        {
            var stored = Read().GetValueOrDefault(address);
            if (stored is null || !stored.ClientKey.StartsWith(Protected, StringComparison.Ordinal)) return stored;
            if (unprotect is null) throw new LgTvConnectionException(Locked);
            try
            {
                return stored with { ClientKey = Encoding.UTF8.GetString(unprotect(Convert.FromBase64String(stored.ClientKey[Protected.Length..]))) };
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                throw new LgTvConnectionException(Locked);
            }
        }
    }

    public IReadOnlyList<string> AddressesWithPin(string pin)
    {
        lock (_gate) return [.. Read().Where(kv => kv.Value.CertificateSha256 == pin).Select(kv => kv.Key)];
    }

    public void Save(string address, WebOsPairing pairing)
    {
        lock (_gate)
        {
            var all = Read();
            all[address] = protect is null ? pairing
                : pairing with { ClientKey = Protected + Convert.ToBase64String(protect(Encoding.UTF8.GetBytes(pairing.ClientKey))) };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written beside the old file, then swapped in, so a crash never leaves half a file (DD-073).
            var temp = path + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(all));
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>
    /// A damaged pairing file is never read as "no pairings": that would accept any TV at the address and lose
    /// the certificate pins (DD-073). Doctor Dudu stops and tells the owner instead.
    /// </summary>
    private Dictionary<string, WebOsPairing> Read()
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, WebOsPairing>>(File.ReadAllText(path))
                ?? throw new LgTvConnectionException(Damaged);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new LgTvConnectionException(Damaged);
        }
    }

    private const string Locked = "The LG pairing is locked to another Windows user (or Windows was reinstalled), so Doctor Dudu will not use it. Pair the TV again.";
    private const string Damaged = "Doctor Dudu's LG pairing file is damaged, so it will not connect to any LG TV (it could not tell your TVs from others). Close Doctor Dudu and rename lg-tv-pairings.json in its live folder to pair again.";
}
