using System.Text.Json.Nodes;
using DoctorDudu.Application;
using DoctorDudu.Transport.WebOS;

namespace DoctorDudu.Tests;

/// <summary>DD-073/074: LG pairing fails closed, malformed messages never crash, launches need a verified TV.</summary>
public static class LgSafetyTests
{
    [Test("DD-073")]
    public static void A_damaged_pairing_file_is_never_read_as_no_pairings_and_is_not_overwritten()
    {
        using var dir = new TempDir();
        var path = dir.File("lg-tv-pairings.json");
        File.WriteAllText(path, "{ not json");
        var store = new FilePairingStore(path);
        Check.Throws<LgTvConnectionException>(() => store.Load("tv"), "load");
        Check.Throws<LgTvConnectionException>(() => store.Save("tv", new WebOsPairing("k", null)), "save");
        Check.Equal("{ not json", File.ReadAllText(path), "left as it was");

        var good = new FilePairingStore(dir.File("ok.json"));
        good.Save("tv", new WebOsPairing("k", new string('a', 64)));
        Check.Equal("k", good.Load("tv")!.ClientKey);
        Check.False(File.Exists(dir.File("ok.json") + ".new"), "saved atomically");
    }

    [Test("DD-094")]
    public static void The_client_key_is_stored_os_protected_and_a_locked_store_is_refused()
    {
        using var dir = new TempDir();
        var path = dir.File("p.json");
        static byte[] Flip(byte[] b) => b.Select(x => (byte)(x ^ 0x5A)).ToArray();
        var store = new FilePairingStore(path, Flip, Flip);
        store.Save("tv", new WebOsPairing("secret-client-key", new string('a', 64)));
        Check.DoesNotContain("secret-client-key", File.ReadAllText(path), "never in plain text");
        Check.Equal("secret-client-key", store.Load("tv")!.ClientKey);
        Check.Throws<LgTvConnectionException>(() => new FilePairingStore(path, Flip, _ => throw new System.Security.Cryptography.CryptographicException()).Load("tv"), "locked");
        Check.Equal(null, new WebOsConnector(new NeverOpened(), store).RecordKey("tv"), "an old pairing without its own record id keeps no record until it is read again");
    }

    [Test("DD-112")]
    public static void The_tv_record_is_a_random_id_bound_to_the_full_pin_and_never_the_address()
    {
        using var dir = new TempDir();
        var store = new FilePairingStore(dir.File("p.json"));
        var lg = new WebOsConnector(new NeverOpened(), store);
        var id = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        Check.Equal(null, lg.RecordKey("tv-at-a"), "not paired: no record, and never the address");
        store.Save("tv-at-a", new WebOsPairing("k", new string('a', 64), id));
        Check.Equal("tv-" + id, lg.RecordKey("tv-at-a"));
        Check.Equal(null, lg.RecordKey("tv-at-b"), "another address has no record of its own");
        // The same certificate paired at a second address: one TV seen twice, or two TVs sharing a certificate. Neither keeps a record.
        store.Save("tv-at-b", new WebOsPairing("k2", new string('a', 64), Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))));
        Check.Equal(null, lg.RecordKey("tv-at-a"), "duplicate certificate quarantined");
        Check.Equal(null, lg.RecordKey("tv-at-b"));
        // A short (truncated) pin or a damaged store never yields a record.
        store.Save("tv-at-c", new WebOsPairing("k3", new string('b', 16), id));
        Check.Equal(null, lg.RecordKey("tv-at-c"), "full pin only");
        File.WriteAllText(dir.File("p.json"), "{damaged");
        Check.Equal(null, lg.RecordKey("tv-at-a"), "unreadable store: fail closed");
    }

    [Test("DD-110")]
    public static async Task The_read_only_build_refuses_tv_launches_at_the_composition_boundary()
    {
        var inner = new CountingLg();
        ILgTvConnector lg = new ReadOnlyLgConnector(inner);
        Check.Equal(ReadOnlyLgConnector.Refused, await lg.OpenSettingsAsync("tv", CancellationToken.None));
        Check.Equal(ReadOnlyLgConnector.Refused, await lg.OpenSoftwareUpdateAsync("tv", CancellationToken.None));
        Check.Equal(0, inner.Launches, "a direct call never reaches the TV connector");
        await lg.ReadAsync("tv", null, CancellationToken.None);
        Check.Equal(1, inner.Reads, "reading still works");
    }

    private sealed class CountingLg : ILgTvConnector
    {
        public int Launches;
        public int Reads;
        public Task<LgTvReport> ReadAsync(string address, IProgress<string>? progress, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new LgTvReport(address, null, null, null, null, [], null, true, [], DateTimeOffset.Now));
        }
        public Task<string> OpenSettingsAsync(string address, CancellationToken ct) { Launches++; return Task.FromResult("sent"); }
        public Task<string> OpenSoftwareUpdateAsync(string address, CancellationToken ct) { Launches++; return Task.FromResult("sent"); }
    }

    [Test("DD-073")]
    public static async Task Launching_needs_a_tv_already_paired_with_a_pinned_certificate()
    {
        using var dir = new TempDir();
        var store = new FilePairingStore(dir.File("p.json"));
        store.Save("192.168." + "1.40", new WebOsPairing("k", null)); // paired over plain ws: no pin
        var connector = new WebOsConnector(new NeverOpened(), store);
        var r = await connector.OpenSettingsAsync("192.168." + "1.40", CancellationToken.None);
        Check.Contains("Read the TV first", r);
    }

    private sealed class NeverOpened : IWebOsChannelFactory
    {
        public Task<IWebOsChannel> OpenAsync(string address, string? pinnedCertificate, CancellationToken ct) =>
            throw new InvalidOperationException("must not connect");
    }

    [Test("DD-074")]
    public static void Arrays_and_bare_values_from_a_tv_are_ignored_not_indexed()
    {
        foreach (var text in new[] { "[1,2,3]", "42", "\"x\"", "{\"apps\":{\"id\":1}}", "{\"apps\":[1,[2],\"s\",{\"id\":[1]}]}" })
        {
            var node = JsonNode.Parse(text);
            Check.Equal(null, WebOsParsers.Str(node, "id"));
            Check.False(WebOsParsers.Bool(node, "returnValue"));
            Check.Equal(0, WebOsParsers.Apps(node).Count, text);
        }
        Check.True(WebSocketChannel.InboxLimit <= 256 && WebSocketChannel.SessionByteLimit <= 32L * 1024 * 1024, "bounded");
    }
}

/// <summary>DD-066: the installation secret is OS-protected when the desktop supplies protection, and never silently replaced.</summary>
public static class SecretTests
{
    private static byte[] Flip(byte[] b) => b.Select(x => (byte)(x ^ 0x5A)).ToArray();

    [Test("DD-066")]
    public static void An_old_plain_secret_is_migrated_and_a_locked_one_is_never_replaced()
    {
        using var dir = new TempDir();
        var path = dir.File("installation-identity.key");
        var plain = Transport.Live.InstallationSecret.LoadOrCreate(path);
        Check.Equal(64, File.ReadAllBytes(path).Length, "old format");
        var migrated = Transport.Live.InstallationSecret.LoadOrCreate(path, Flip, Flip);
        Check.Equal(plain.SaltHex, migrated.SaltHex, "same identity after migration");
        Check.True(File.ReadAllBytes(path).AsSpan().StartsWith("DDKEY2\n"u8), "now protected");
        Check.Equal(plain.SaltHex, Transport.Live.InstallationSecret.LoadOrCreate(path, Flip, Flip).SaltHex, "reads back");
        Check.Throws<InvalidDataException>(() => Transport.Live.InstallationSecret.LoadOrCreate(path, Flip, _ => throw new System.Security.Cryptography.CryptographicException()));
        Check.Throws<InvalidDataException>(() => Transport.Live.InstallationSecret.LoadOrCreate(path), "not readable without the protection");
    }
}

/// <summary>DD-095: the LG receive path under a hostile or chatty TV, over a real WebSocket on an in-memory pipe.</summary>
public static class LgStressTests
{
    private static (DoctorDudu.Transport.WebOS.WebSocketChannel Client, System.Net.WebSockets.WebSocket Tv) Pair()
    {
        var (a, b) = Fakes.Duplex.Create();
        var tv = System.Net.WebSockets.WebSocket.CreateFromStream(a, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        var client = DoctorDudu.Transport.WebOS.WebSocketChannel.Over(System.Net.WebSockets.WebSocket.CreateFromStream(b, isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero));
        return (client, tv);
    }

    private static Task Send(System.Net.WebSockets.WebSocket tv, string text) =>
        tv.SendAsync(System.Text.Encoding.UTF8.GetBytes(text), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

    [Test("DD-095")]
    public static async Task A_flood_of_unsolicited_messages_stays_bounded_and_the_reply_still_arrives()
    {
        var (client, tv) = Pair();
        await using (client)
        {
            for (var i = 0; i < 2000; i++) await Send(tv, "{\"type\":\"response\",\"id\":\"push\",\"payload\":{}}");
            await Send(tv, "{\"type\":\"response\",\"id\":\"dd9\",\"payload\":{\"returnValue\":true}}");
            await Task.Delay(300);
            Check.True(client.Waiting <= DoctorDudu.Transport.WebOS.WebSocketChannel.InboxLimit, "inbox bounded: " + client.Waiting);
            string? got = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (got is null || !got.Contains("dd9", StringComparison.Ordinal)) got = await client.ReceiveAsync(cts.Token);
            Check.Contains("returnValue", got, "the awaited reply gets through the flood");
        }
    }

    [Test("DD-095")]
    public static async Task Closing_with_a_full_queue_does_not_hang_and_malformed_messages_never_throw()
    {
        var (client, tv) = Pair();
        for (var i = 0; i < 600; i++) await Send(tv, i % 3 == 0 ? "[1,2,3]" : i % 3 == 1 ? "{not json" : "{\"type\":7,\"id\":[1]}");
        await Task.Delay(300);
        var dispose = client.DisposeAsync().AsTask();
        Check.True(await Task.WhenAny(dispose, Task.Delay(5000)) == dispose, "disposal completes with a full queue");
    }

    [Test("DD-095")]
    public static async Task More_than_the_session_byte_limit_closes_the_connection()
    {
        var (client, tv) = Pair();
        await using (client)
        {
            var big = "{\"type\":\"x\",\"pad\":\"" + new string('a', 1024 * 1024) + "\"}";
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 40; i++) { try { await Send(tv, big); } catch (Exception) { return; } }
            });
            var seen = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (await client.ReceiveAsync(cts.Token) is not null) seen++;
            Check.True(seen <= 33, "stopped near 32 MB: " + seen);
        }
    }
}
