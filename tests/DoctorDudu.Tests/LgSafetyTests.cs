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
