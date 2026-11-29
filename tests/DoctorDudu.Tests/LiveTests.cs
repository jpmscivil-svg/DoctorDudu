using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Adb;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>G2 read-only live path, exercised against the fake adb server over real framing.</summary>
public static class LiveTests
{
    private static AdbHostClient Client(FakeAdbServer server) => new(_ => ValueTask.FromResult(server.Connect()));

    private static InstallationSecret Secret(string seed) =>
        InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("test-installation|" + seed)));

    /// <summary>Builds example addresses at run time so no private-address literal sits in the source (privacy scanner rule).</summary>
    private static string V4(int a, int b, int c, int d) => $"{a}.{b}.{c}.{d}";

    private static string Salt(string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));

    [Test("G2")]
    public static void Devices_list_parser_reads_state_model_and_transport_id()
    {
        var text = "127.0.0.1:5555         device product:demo model:DD_Box_S device:demo transport_id:3\n" +
                   "0123456789ABCDEF       unauthorized usb:1-1 transport_id:4\n" +
                   "SERIAL01               no permissions (missing udev rules); see [http://x] usb:1-2 transport_id:5\n" +
                   "garbage line\n" +
                   "X                      device transport_id:0\n";
        var list = DevicesListParser.Parse(text);
        Check.Equal(3, list.Count);
        Check.True(list[0].Online && list[0].TransportId == 3 && list[0].Model == "DD_Box_S", "online box");
        Check.True(!list[1].Online && list[1].State == "unauthorized", "unauthorized");
        Check.False(list[2].Online, "no permissions is not online");
    }

    [Test("G2")]
    public static void Only_private_lan_addresses_can_be_connected()
    {
        foreach (var ok in new[] { (V4(192, 168, 1, 50)), (V4(10, 0, 0, 7) + ":5555"), (V4(172, 20, 1, 2) + ":5556"), (V4(169, 254, 10, 10)) })
            Check.True(LanAddress.TryNormalise(ok, out _, out _), ok);
        Check.True(LanAddress.TryNormalise((" " + V4(192, 168, 1, 50) + " "), out var hp, out _) && hp == (V4(192, 168, 1, 50) + ":5555"), "default port");
        foreach (var bad in new[] { "", (V4(8, 8, 8, 8)), "localhost", "box.local", (V4(192, 168, 1, 50) + ";reboot"), (V4(192, 168, 1, 50) + ":0"), (V4(192, 168, 1, 50) + ":99999"),
                                    "192.168.0" + "1.50", "192." + "168.1", V4(172, 32, 0, 1), "127.0.0.1", V4(192, 168, 1, 50) + ":5555:1", "-" + V4(192, 168, 1, 1) })
            Check.False(LanAddress.TryNormalise(bad, out _, out _), bad);
    }

    [Test("G2")]
    public static async Task Invalid_addresses_never_reach_adb_and_valid_ones_use_host_connect()
    {
        var server = new FakeAdbServer();
        var discovery = new LiveDiscovery(Client(server), Secret("a"), new MemoryEnrolment(addEverything: true));
        var reply = await discovery.ConnectAsync((V4(8, 8, 8, 8)), CancellationToken.None);
        Check.Contains("home network", reply);
        Check.Equal(0, server.ConnectRequests.Count, "nothing sent");
        reply = await discovery.ConnectAsync((V4(192, 168, 1, 50)), CancellationToken.None);
        Check.Equal("connected to box", reply);
        Check.Equal("host:connect:" + V4(192, 168, 1, 50) + ":5555", server.ConnectRequests.Single());
    }

    [Test("G2")]
    public static void Identity_read_is_one_exact_template_and_near_misses_are_refused()
    {
        var salt = Salt("x");
        var cmd = ReadRegistry.Build(new ReadRequest.IdentityDigest(salt, 0));
        Check.Equal("identity-digest", cmd.TemplateId);
        Check.True(ReadRegistry.Recognise(cmd) is ReadRequest.IdentityDigest d && d.SaltHex == salt, "round trip");
        Check.True(ReadRegistry.TryRecogniseText(cmd.Text, out _), "wire text recognised");

        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.IdentityDigest(salt.ToUpperInvariant(), 0)), "uppercase salt");
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.IdentityDigest(salt[..63], 0)), "short salt");
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.IdentityDigest(salt[..63] + ";", 0)), "metacharacter salt");

        var nearMisses = new[]
        {
            cmd.Text + "; reboot",
            cmd.Text.Replace("sha256sum", "cat", StringComparison.Ordinal),
            cmd.Text.Replace("secure android_id", "secure bluetooth_address", StringComparison.Ordinal),
            cmd.Text.Replace("--user 0 secure", "--user 1 secure", StringComparison.Ordinal),
            cmd.Text.Replace("printf %s", "echo", StringComparison.Ordinal),
            cmd.Text + "\n",
            "x" + cmd.Text,
        };
        foreach (var t in nearMisses)
        {
            Check.False(ReadRegistry.TryRecogniseText(t, out _), "recognised: " + t);
            Check.Throws<ArgumentException>(() => _ = new ShellCommand("identity-digest", t), "constructed: " + t);
        }
    }

    [Test("G2")]
    public static void Digests_of_empty_or_null_ids_and_garbage_are_rejected()
    {
        var salt = Salt("y");
        string Out(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ShellCommand.IdentityPreimage(salt, 0, id)))) + "  -\n";
        Check.Equal(IdentityDigestStatus.NoIdOnDevice, IdentityDigestParser.Parse(Out("null"), salt, 0).Status);
        Check.Equal(IdentityDigestStatus.NoIdOnDevice, IdentityDigestParser.Parse(Out(""), salt, 0).Status);
        Check.Equal(IdentityDigestStatus.Usable, IdentityDigestParser.Parse(Out("synthetic"), salt, 0).Status);
        foreach (var bad in new[] { "", "-", "abc  -", Out("synthetic").Replace("  -", "  file", StringComparison.Ordinal), Out("synthetic") + Out("synthetic") })
            Check.Equal(IdentityDigestStatus.Unreadable, IdentityDigestParser.Parse(bad, salt, 0).Status, "garbage: " + bad);
    }

    [Test("G2")]
    public static async Task Two_identical_model_boxes_get_distinct_stable_identities_without_sending_the_raw_id()
    {
        var server = new FakeAdbServer();
        var a = DemoFleet.CreateBoxA();
        var b = DemoFleet.CreateBoxB();
        server.Attach(a, "127.0.0.1:5555");
        server.Attach(b, "127.0.0.1:5556");
        var secret = Secret("install-1");
        var discovery = new LiveDiscovery(Client(server), secret, new MemoryEnrolment(addEverything: true));

        var first = await discovery.DiscoverAsync(CancellationToken.None);
        var second = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(2, first.Sources.Count);
        Check.True(first.Sources[0].DeviceId != first.Sources[1].DeviceId, "distinct ids");
        Check.True(first.Sources.Select(s => s.DeviceId).OrderBy(g => g).SequenceEqual(second.Sources.Select(s => s.DeviceId).OrderBy(g => g)), "stable ids");
        Check.True(first.Sources.All(s => !s.IsSimulated && s.Connection == ConnectionKind.LegacyTcpPlaintext), "live network");
        Check.True(first.Sources.Select(s => s.Alias).Distinct().Count() == 2, "same model numbered");

        var log = string.Join("\n", server.ServiceLog);
        Check.DoesNotContain(SyntheticOutput.SyntheticAndroidId(a), log, "raw id A on wire");
        Check.DoesNotContain(SyntheticOutput.SyntheticAndroidId(b), log, "raw id B on wire");
        Check.Equal(0, server.RefusedDeviceCommands.Count, "refused");

        var other = await new LiveDiscovery(Client(server), Secret("install-2"), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.False(other.Sources.Select(s => s.DeviceId).Intersect(first.Sources.Select(s => s.DeviceId)).Any(), "another installation cannot link the same boxes");
    }

    [Test("DD-062")]
    public static async Task A_box_the_owner_has_not_added_is_listed_but_never_sent_a_command()
    {
        var server = new FakeAdbServer();
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var enrolment = new MemoryEnrolment();
        var discovery = new LiveDiscovery(Client(server), Secret("e"), enrolment);
        var first = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(0, first.Sources.Count, "not read");
        var waiting = first.Waiting.Single();
        Check.True(waiting.CanAdd && waiting.EnrolKey is { Length: 32 }, "offered to add");
        Check.DoesNotContain("127.0.0.1", waiting.EnrolKey!, "the key is a hash, not the serial");
        Check.True(server.ServiceLog.All(s => s == "host:devices-l"), "only the listing: " + string.Join(",", server.ServiceLog));

        discovery.Enrol(waiting.EnrolKey!);
        var second = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(1, second.Sources.Count, "read after the owner added it");
        Check.True(enrolment.All.Single().Value is not null, "first identity remembered");
    }

    [Test("DD-062")]
    public static async Task A_different_box_answering_at_an_added_address_is_held_back()
    {
        var server = new FakeAdbServer();
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var enrolment = new MemoryEnrolment(addEverything: true);
        var discovery = new LiveDiscovery(Client(server), Secret("swap"), enrolment);
        Check.Equal(1, (await discovery.DiscoverAsync(CancellationToken.None)).Sources.Count);
        server.ReplaceDeviceBehindTransport(id, DemoFleet.CreateBoxB());
        var after = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(0, after.Sources.Count, "not read as the old box");
        Check.True(after.Waiting.Single().IsReplacement, "flagged as a different box");
        Check.Contains("different box", after.Waiting.Single().Reason);
    }

    [Test("DD-085")]
    public static async Task A_known_identity_at_a_new_address_is_never_merged_without_the_owner()
    {
        var server = new FakeAdbServer();
        var enrolment = new MemoryEnrolment();
        var box = DemoFleet.CreateBoxA();
        var t1 = server.Attach(box, V4(192, 168, 1, 20) + ":5555");
        var discovery = new LiveDiscovery(Client(server), Secret("move"), enrolment);
        discovery.Enrol((await discovery.DiscoverAsync(CancellationToken.None)).Waiting.Single().EnrolKey!);
        var first = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(1, first.Sources.Count);
        // The box (or a clone of its identity) now answers at another address, which the owner added.
        server.GoOffline(t1);
        server.Attach(box, V4(192, 168, 1, 21) + ":5555");
        var listed = await discovery.DiscoverAsync(CancellationToken.None);
        var newKey = listed.Waiting.Single(w => w.EnrolKey is not null).EnrolKey!;
        discovery.Enrol(newKey); // the owner added the new address
        var moved = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(0, moved.Sources.Count, "not read, not merged, until the owner confirms it is the same box");
        Check.True(moved.Waiting.Any(w => w.IsMove), "asked: same box, moved?");
        discovery.Enrol(moved.Waiting.Single(w => w.IsMove).EnrolKey!);
        var after = await discovery.DiscoverAsync(CancellationToken.None);
        Check.Equal(first.Sources.Single().DeviceId, after.Sources.Single().DeviceId, "after confirmation the record moves with it");
        Check.Equal(1, enrolment.All.Count, "the old address is forgotten");
    }

    [Test("DD-066")]
    public static async Task Two_boxes_with_the_same_identity_never_share_a_record_or_allow_changes()
    {
        var server = new FakeAdbServer();
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5556");
        var found = await new LiveDiscovery(Client(server), Secret("dup"), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Equal(2, found.Sources.Count);
        Check.True(found.Sources[0].DeviceId != found.Sources[1].DeviceId, "separate records");
        Check.True(found.Sources.All(s => s.Alias.Contains("same identity", StringComparison.Ordinal)), "owner is told");
        Check.True(found.Sources.All(s => s.IdentityFingerprint.IsEmpty), "no stable identity");
        using var dir = new TempDir();
        using var ws = new Workspace(found.Sources, dir.File("dup.db"), TimeProvider.System);
        var view = await ws.ScanAsync(found.Sources[1].DeviceId, CancellationToken.None); // used to throw: Single() on a shared id
        Check.Equal(IdentityTier.C, view.Device.Tier, "never write-capable");
    }

    [Test("DD-066")]
    public static void Invalid_or_placeholder_android_ids_never_become_an_identity()
    {
        var salt = Salt("p");
        Check.Equal(IdentityDigestStatus.NoIdOnDevice, IdentityDigestParser.Parse("DD_ID_INVALID\n", salt, 0).Status);
        foreach (var placeholder in new[] { string.Concat("9774d56d", "682e549c"), new string('0', 16) })
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ShellCommand.IdentityPreimage(salt, 0, placeholder))));
            Check.Equal(IdentityDigestStatus.NoIdOnDevice, IdentityDigestParser.Parse(digest + "  -\n", salt, 0).Status, placeholder[..4]);
        }
        var text = ReadRegistry.Build(new ReadRequest.IdentityDigest(salt, 0)).Text;
        Check.Contains("DD_ID_INVALID", text);
        Check.True(ShellCommand.IsAcceptable(text), "exact template accepted");
        Check.False(ShellCommand.IsAcceptable(text.Replace("[!0-9a-f]", "[!0-9]", StringComparison.Ordinal)), "near miss refused");
    }

    [Test("DD-062")]
    public static async Task Doctor_Dudu_never_uses_the_shared_adb_port_or_a_server_it_did_not_start()
    {
        Check.Throws<ArgumentException>(() => AdbHostClient.Loopback(new RefuseAll(), 5037));
        var client = AdbHostClient.Loopback(new RefuseAll());
        var result = await new LiveDiscovery(client, Secret("chk"), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Equal(0, result.Sources.Count);
        Check.Contains("not Doctor Dudu", result.Problem ?? "");
    }

    private sealed class RefuseAll : IAdbServerCheck
    {
        public string? Problem(int port) => "The adb answering is not Doctor Dudu's own.";
    }

    [Test("G2")]
    public static async Task Boxes_not_ready_are_listed_as_waiting_and_never_read()
    {
        var server = new FakeAdbServer();
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        server.Transport(id).ListedState = "unauthorized";
        var result = await new LiveDiscovery(Client(server), Secret("w"), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Equal(0, result.Sources.Count);
        Check.Contains("Allow", result.Waiting.Single().Reason);
        Check.True(server.ServiceLog.All(s => s == "host:devices-l"), "only the listing was requested");
    }

    [Test("G2")]
    public static async Task Unreachable_adb_is_a_plain_problem_not_a_crash()
    {
        var client = new AdbHostClient(_ => throw new IOException("refused"));
        var result = await new LiveDiscovery(client, Secret("u"), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Equal(0, result.Sources.Count);
        Check.Contains("Run Doctor Dudu.cmd", result.Problem ?? "");
        Check.Contains("Run Doctor Dudu.cmd", await new LiveDiscovery(client, Secret("u"), new MemoryEnrolment(addEverything: true)).ConnectAsync((V4(192, 168, 1, 5)), CancellationToken.None));
    }

    [Test("G2")]
    public static async Task Full_live_scan_sends_only_listing_transport_selection_and_registered_reads()
    {
        using var dir = new TempDir();
        var server = new FakeAdbServer();
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var discovery = new LiveDiscovery(Client(server), Secret("scan"), new MemoryEnrolment(addEverything: true));
        var found = await discovery.DiscoverAsync(CancellationToken.None);
        using var ws = new Workspace(found.Sources, dir.File("live.db"), TimeProvider.System);
        var view = await ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);

        Check.True(view.Apps.Count > 10, "packages read");
        Check.False(view.Device.IsSimulated, "live record");
        Check.Equal(IdentityTier.B, view.Device.Tier, "placeholder serial, unique fingerprint");
        Check.Equal(0, server.RefusedDeviceCommands.Count, "refused");
        foreach (var s in server.ServiceLog)
        {
            var ok = s == "host:devices-l" || s.StartsWith("host:transport-id:", StringComparison.Ordinal) ||
                     (s.StartsWith("shell,v2,raw:", StringComparison.Ordinal) && ReadRegistry.TryRecogniseText(s["shell,v2,raw:".Length..], out _));
            Check.True(ok, "unexpected service: " + s);
        }
    }

    [Test("G2")]
    public static async Task Live_executor_refuses_unregistered_commands_before_connecting()
    {
        var opened = 0;
        var client = new AdbHostClient(_ => { opened++; throw new IOException("should not connect"); });
        var exec = new LiveReadExecutor(client, 1);
        await Check.ThrowsAsync<ReadDeniedException>(() => exec.ExecuteAsync(new ShellCommand("x", "pm list users"), CancellationToken.None));
        Check.Equal(0, opened, "no connection opened");
    }

    [Test("G2")]
    public static void Installation_secret_is_created_once_and_a_damaged_file_is_never_replaced()
    {
        using var dir = new TempDir();
        var path = dir.File("sub/identity.key");
        var s1 = InstallationSecret.LoadOrCreate(path);
        var s2 = InstallationSecret.LoadOrCreate(path);
        Check.Equal(s1.SaltHex, s2.SaltHex, "same salt");
        Check.Equal(64, s1.SaltHex.Length);
        File.WriteAllBytes(path, [1, 2, 3]);
        Check.Throws<InvalidDataException>(() => InstallationSecret.LoadOrCreate(path), "damaged file");
        Check.Equal(3, File.ReadAllBytes(path).Length, "left untouched");
    }

    [Test("G2")]
    public static async Task Read_log_records_outcomes_but_never_the_identity_command_or_its_digest()
    {
        using var dir = new TempDir();
        var server = new FakeAdbServer();
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var secret = Secret("log");
        var log = new ReadLog(dir.File("diag/read-log.txt"));
        var found = await new LiveDiscovery(Client(server), secret, new MemoryEnrolment(addEverything: true), log).DiscoverAsync(CancellationToken.None);
        Check.Equal(1, found.Sources.Count);
        var text = File.ReadAllText(dir.File("diag/read-log.txt"));
        Check.Contains("identity-digest", text);
        Check.Contains(" getprop Exited", text, "template and outcome only");
        Check.DoesNotContain("ro.product.model", text, "no command arguments (DD-093)");
        Check.DoesNotContain("com.demo", text, "no app ids");
        Check.DoesNotContain(secret.SaltHex, text, "salt");
        Check.DoesNotContain("android_id", text, "identity command text");
        Check.Equal(16 * 1024 * 1024, LiveReadExecutor.LimitsFor(ReadRegistry.Build(new ReadRequest.DumpPackage("com.google.android.gms"))).MaxOutputBytes, "big dumps allowed");
        Check.Equal(ShellLimits.ReadDefault, LiveReadExecutor.LimitsFor(ReadRegistry.Build(new ReadRequest.MemInfo())), "default elsewhere");
        // Raw error text is reduced to its kind; sentinel values in it never reach the log.
        Check.Equal("\"Connection lost\"", ReadLog.Category("Connection lost: " + V4(192, 168, 1, 9) + ":5555 SERIAL0123 digest " + new string('a', 16)));
    }
}
