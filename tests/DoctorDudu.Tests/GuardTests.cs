using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Domain;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Tests.Guard;

namespace DoctorDudu.Tests;

/// <summary>
/// E1 / E5 / T10 / T11 in simulation only. These exercise host-side decisions and device-side ordering
/// with a fake ledger. They are not lab tests and prove nothing about real Android shells.
/// </summary>
public static class GuardTests
{
    private const string Pkg = "com.demo.oem.analytics";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    // Synthetic identifiers are derived at runtime so no identifier-shaped literal exists in the repository.
    private static string SyntheticId(string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-android-id/" + seed)))[..16];
    private static string Hex(int bytes, string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).Concat(SHA256.HashData(Encoding.UTF8.GetBytes(seed + "2"))).ToArray())[..(bytes * 2)];

    private sealed record Rig(GuardDevice Device, GuardHost Host, GuardArgs Args, EnrolledIdentity Enrolled, MemoryJournal Journal, byte[] HostKey);

    private static Rig Build(string deviceSeed = "box-a", string enrolledSeed = "box-a", EnabledState state = EnabledState.Default, Transition t = Transition.DisableUser)
    {
        var hostKey = Encoding.ASCII.GetBytes("synthetic-host-key-for-tests-only");
        var salt = Hex(32, "installation-salt");
        var device = new GuardDevice(SyntheticId(deviceSeed), "boot-1", "syn/ddbox:9/A/1");
        device.Ledger[(0, Pkg)] = state;
        var enrolledDigest = GuardWire.DeviceDigest(salt, SyntheticId(enrolledSeed));
        var enrolled = new EnrolledIdentity(GuardWire.HostHmac(hostKey, enrolledDigest), "boot-1", "syn/ddbox:9/A/1");
        var journal = new MemoryJournal();
        return new Rig(device, new GuardHost(hostKey, journal), new GuardArgs(Hex(16, "nonce-" + deviceSeed), salt, Pkg, 0, t), enrolled, journal, hostKey);
    }

    private static async Task<(GuardResult Result, TapStream Tap)> Run(Rig rig, EnabledState expected, Action<PipeEnd>? tamperHostSide = null)
    {
        var (hostEnd, deviceEnd) = Duplex.Create(fragment: true);
        var tap = new TapStream(hostEnd);
        var deviceTask = rig.Device.RunAsync(deviceEnd, rig.Args, Timeout, default);
        tamperHostSide?.Invoke(hostEnd);
        var result = await rig.Host.RunAsync(tap, rig.Args, rig.Enrolled, expected, Timeout, default);
        tap.Dispose();
        await deviceTask;
        return (result, tap);
    }

    [Test("E1-sim")]
    public static async Task Happy_path_one_mutation_verified_by_read_back()
    {
        var rig = Build();
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.Verified, r.Outcome, r.Reason);
        Check.Equal(1, rig.Device.AppliedMutations.Count);
        Check.Equal(EnabledState.DisabledUser, rig.Device.Ledger[(0, Pkg)]);
        Check.Equal(1, rig.Journal.Intents.Count);
    }

    [Test("E1-sim")]
    public static async Task Wrong_device_behind_the_same_stream_gets_no_commit()
    {
        var rig = Build(deviceSeed: "box-b", enrolledSeed: "box-a");
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.RefusedBeforeCommit, r.Outcome);
        Check.False(r.CommitSent, "no COMMIT");
        Check.Equal(0, rig.Device.AppliedMutations.Count);
        Check.Equal(0, rig.Journal.Intents.Count);
    }

    [Test("E1-sim")]
    public static async Task Reboot_firmware_state_and_user_mismatches_are_refused_before_commit()
    {
        var reboot = Build(); reboot.Device.BootId = "boot-2";
        var firmware = Build(); firmware.Device.Build = "syn/ddbox:12/B/2";
        var state = Build(state: EnabledState.Enabled);
        foreach (var (rig, expected, what) in new[] { (reboot, EnabledState.Default, "reboot"), (firmware, EnabledState.Default, "firmware"), (state, EnabledState.Default, "state") })
        {
            var (r, _) = await Run(rig, expected);
            Check.Equal(GuardOutcome.RefusedBeforeCommit, r.Outcome, what);
            Check.Equal(0, rig.Device.AppliedMutations.Count, what);
        }
    }

    [Test("E1-sim")]
    public static async Task State_changed_between_challenge_and_commit_is_refused_by_the_device()
    {
        var rig = Build();
        rig.Device.BetweenCommitAndRecheck = () => rig.Device.Ledger[(0, Pkg)] = EnabledState.Enabled;
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.NotApplied, r.Outcome, r.Reason);
        Check.Equal(0, rig.Device.AppliedMutations.Count);
    }

    [Test("E1-sim")]
    public static async Task Identity_swap_after_commit_is_caught_by_the_device_recheck()
    {
        var rig = Build();
        rig.Device.BetweenCommitAndRecheck = () => rig.Device.RawAndroidId = SyntheticId("box-b");
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.NotApplied, r.Outcome);
        Check.Equal(0, rig.Device.AppliedMutations.Count);
    }

    [Test("E5-sim")]
    public static async Task Wrong_nonce_partial_commit_eof_and_held_open_stream_never_mutate()
    {
        // Wrong nonce and partial line: drive the device directly with a hostile host.
        foreach (var hostile in new[] { "COMMIT " + new string('0', 32) + "\n", "COMMIT ", "COMMIT x\n", "commit " })
        {
            var rig = Build();
            var (hostEnd, deviceEnd) = Duplex.Create();
            var run = rig.Device.RunAsync(deviceEnd, rig.Args, TimeSpan.FromMilliseconds(300), default);
            await GuardWire.ReadFrameAsync(hostEnd, default);
            await hostEnd.WriteAsync(Encoding.ASCII.GetBytes(hostile));
            await run;
            Check.Equal(0, rig.Device.AppliedMutations.Count, "hostile: " + hostile.Trim());
        }

        // EOF before commit.
        var eof = Build();
        var (h1, d1) = Duplex.Create();
        var t1 = eof.Device.RunAsync(d1, eof.Args, Timeout, default);
        await GuardWire.ReadFrameAsync(h1, default);
        h1.CloseOutput();
        await t1;
        Check.Equal(0, eof.Device.AppliedMutations.Count, "EOF");

        // Held open with no input at all: the real deadline fires (DD-061), separate from EOF.
        var held = Build();
        var (h2, d2) = Duplex.Create();
        var started = DateTime.UtcNow;
        await held.Device.RunAsync(d2, held.Args, TimeSpan.FromMilliseconds(250), default);
        Check.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(200), "waited for the deadline");
        Check.Equal(0, held.Device.AppliedMutations.Count, "timeout");
        GC.KeepAlive(h2);
    }

    [Test("E1-sim")]
    public static async Task Intent_that_cannot_be_made_durable_blocks_the_commit()
    {
        var rig = Build();
        rig.Journal.FailNext = true;
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.RefusedBeforeCommit, r.Outcome);
        Check.False(r.CommitSent, "no COMMIT");
        Check.Equal(0, rig.Device.AppliedMutations.Count);
    }

    [Test("E1-sim")]
    public static async Task Disconnect_after_commit_is_unknown_and_never_retried()
    {
        var rig = Build();
        rig.Device.DropStreamAfterApply = true;
        var (r, _) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.Unknown, r.Outcome);
        Check.True(r.CommitSent, "COMMIT was sent once");
        Check.Equal(1, rig.Journal.Intents.Count, "single attempt");
    }

    [Test("E1-sim")]
    public static async Task Malformed_duplicate_and_oversize_challenges_are_refused()
    {
        string[] frames =
        [
            "DDF1 CHALLENGE short 5\nabcde",
            "DDF1 CHALLENGE " + new string('a', 32) + " 9999\n",
            "DDF1 CHALLENGE " + new string('a', 32) + " 9\ndigest=x;",
            "DDF2 CHALLENGE " + new string('a', 32) + " 1\nx",
        ];
        foreach (var raw in frames)
        {
            var rig = Build();
            var (hostEnd, fakeDevice) = Duplex.Create();
            await fakeDevice.WriteAsync(Encoding.ASCII.GetBytes(raw));
            fakeDevice.CloseOutput();
            var r = await rig.Host.RunAsync(hostEnd, rig.Args, rig.Enrolled, EnabledState.Default, Timeout, default);
            Check.Equal(GuardOutcome.RefusedBeforeCommit, r.Outcome, raw[..Math.Min(20, raw.Length)]);
        }
        var dupRig = Build();
        var payload = "digest=" + new string('a', 64) + ";digest=" + new string('b', 64);
        var (h, d) = Duplex.Create();
        await d.WriteAsync(GuardWire.Frame("CHALLENGE", dupRig.Args.NonceHex, payload));
        d.CloseOutput();
        Check.Equal(GuardOutcome.RefusedBeforeCommit, (await dupRig.Host.RunAsync(h, dupRig.Args, dupRig.Enrolled, EnabledState.Default, Timeout, default)).Outcome, "duplicate keys");
    }

    [Test("E7-sim")]
    public static async Task Observe_only_and_denied_transitions_never_open_a_stream()
    {
        var rig = Build(state: EnabledState.Disabled);
        var (hostEnd, _) = Duplex.Create();
        var r = await rig.Host.RunAsync(hostEnd, rig.Args, rig.Enrolled, EnabledState.Disabled, Timeout, default);
        Check.Equal(GuardOutcome.RefusedBeforeCommit, r.Outcome);
        Check.Contains("policy", r.Reason);
    }

    [Test("T10-sim")]
    public static async Task T10_wire_capture_contains_no_raw_android_id()
    {
        var rig = Build();
        var (r, tap) = await Run(rig, EnabledState.Default);
        Check.Equal(GuardOutcome.Verified, r.Outcome);
        var wire = Encoding.ASCII.GetString(tap.Sent.ToArray()) + Encoding.ASCII.GetString(tap.Received.ToArray());
        Check.DoesNotContain(rig.Device.RawAndroidId, wire, "wire");
        Check.DoesNotContain(rig.Device.RawAndroidId.ToUpperInvariant(), wire.ToUpperInvariant(), "wire (case-insensitive)");
        Check.Contains("COMMIT " + rig.Args.NonceHex, wire);
    }

    [Test("T11-sim")]
    public static void T11_installation_salt_and_key_make_duplicates_detectable_and_distinct_ids_separate()
    {
        var key = Encoding.ASCII.GetBytes("synthetic-host-key-for-tests-only");
        var salt = Hex(32, "installation-salt");
        var a1 = GuardWire.HostHmac(key, GuardWire.DeviceDigest(salt, SyntheticId("box-a")));
        var a2 = GuardWire.HostHmac(key, GuardWire.DeviceDigest(salt, SyntheticId("box-a")));
        var b = GuardWire.HostHmac(key, GuardWire.DeviceDigest(salt, SyntheticId("box-b")));
        Check.True(CryptographicOperations.FixedTimeEquals(a1, a2), "same ID, two records: duplicate detected");
        Check.False(CryptographicOperations.FixedTimeEquals(a1, b), "different IDs: separate");
        var lostKey = GuardWire.HostHmac(Encoding.ASCII.GetBytes("a-different-key"), GuardWire.DeviceDigest(salt, SyntheticId("box-a")));
        Check.False(CryptographicOperations.FixedTimeEquals(a1, lostKey), "key loss forces re-enrolment");
    }
}
