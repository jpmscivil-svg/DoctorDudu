using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Storage;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Adb;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>G3 guarded changes, end to end against the fake adb server (real framing, on-box guard emulated).</summary>
public static class WriteTests
{
    private sealed class Rig : IDisposable
    {
        public FakeAdbServer Server { get; } = new();
        public TempDir Dir { get; } = new();
        public Workspace Ws { get; private set; } = null!;
        /// <summary>The workspace clock, so a test can move past the settle delay or an approval's expiry.</summary>
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public DeviceView View { get; set; } = null!;
        public long TransportId { get; private set; }
        public LiveDiscovery Discovery { get; private set; } = null!;

        /// <summary>The owner's Find boxes after a session ended (a new, valid session for the same box).</summary>
        public async Task<DeviceView> RediscoverAndScanAsync()
        {
            Ws.SetSources((await Discovery.DiscoverAsync(CancellationToken.None)).Sources);
            View = await Ws.ScanAsync(View.Device.DeviceId, CancellationToken.None);
            return View;
        }

        /// <param name="allow">The owner has allowed changes on this box, with every feature qualified, so the mechanics can be tested.</param>
        public static async Task<Rig> StartAsync(IChangeSender? sender = null, SimulatedDevice? device = null, bool allow = true)
        {
            var rig = new Rig();
            rig.TransportId = rig.Server.Attach(device ?? DemoFleet.CreateBoxA(), "127.0.0.1:5555");
            var client = new AdbHostClient(_ => ValueTask.FromResult(rig.Server.Connect()));
            var secret = InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("g3-tests")));
            rig.Discovery = new LiveDiscovery(client, secret, new MemoryEnrolment(addEverything: true));
            var found = await rig.Discovery.DiscoverAsync(CancellationToken.None);
            rig.Ws = new Workspace(found.Sources, rig.Dir.File("live.db"), rig.Clock, null, sender ?? new ChangeSender());
            if (allow) rig.Ws.Permissions.Set(found.Sources[0].DeviceId, true);
            rig.View = await rig.Ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
            return rig;
        }

        /// <summary>A lab qualification record for exactly this app at the version on screen (production default: none).</summary>
        public void Qualify(string pkg)
        {
            var version = View.Apps.Single(a => a.PackageId == pkg).State!.VersionCode!.Value;
            Ws.Permissions.Qualify(new Qualification(View.Device.DeviceId, View.Device.Firmware.BuildFingerprint, QualifiedFeatures.SwitchOffOn, pkg, version, "test"));
            View = Ws.Refresh(View);
        }

        /// <summary>The owner's Yes to the plan on screen: issued, then confirmed.</summary>
        public ChangeApproval? Approve(string pkg, DeviceAction action)
        {
            var (approval, _) = Ws.RequestApproval(View, pkg, action);
            return approval is not null && Ws.Confirm(approval) ? approval : null;
        }

        public EnabledState DeviceState(string pkg) => Server.Transport(TransportId).Device.Packages.Single(p => p.PackageId == pkg).State;

        /// <summary>The owner's path: qualify this app here (a G4c record), mint the one-shot approval, apply it.</summary>
        public async Task<ChangeResult> Do(string pkg, DeviceAction action)
        {
            if (View.Apps.FirstOrDefault(a => a.PackageId == pkg)?.State?.VersionCode is not null) Qualify(pkg);
            var (approval, why) = Ws.RequestApproval(View, pkg, action);
            if (approval is null) return new ChangeResult(ChangeResultKind.Blocked, why, View);
            if (!Ws.Confirm(approval)) return new ChangeResult(ChangeResultKind.Blocked, "not confirmed", View);
            var r = await Ws.ApplyChangeAsync(View, approval, CancellationToken.None);
            View = r.View;
            return r;
        }

        public void Later() => Clock.Now += Workspace.SettleAfter + TimeSpan.FromSeconds(1);

        public void Dispose() { Ws.Dispose(); Dir.Dispose(); }
    }

    private static string Hex(string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));
    private const string Fp = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0001:user/release-keys";
    private const string BootId = "5b1f0c2e-0d4a-4c9e-9f00-0123456789ab";

    [Test("DD-103")]
    public static void Guarded_command_is_one_exact_template_and_rejects_injection()
    {
        var fp = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0001:user/release-keys";
        const string Boot = "5b1f0c2e-0d4a-4c9e-9f00-0123456789ab";
        var nonce = Hex("n")[..32];
        var tag = Hex("t")[..16];
        var cmd = GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.oem.analytics", nonce, tag);
        Check.True(GuardedCommand.Matches(cmd.Text), "matches its own pattern");
        // ONE package capture: the state shown and the key come from it (DD-113); the role reads are checked (DD-114).
        Check.Contains("if g; then s0=$(dumpsys package com.demo.oem.analytics); e=$?; echo DD_STATE_" + tag + "; printf '%s\\n' \"$s0\"; echo DD_STATE_END_" + tag + " $e; " +
                       "k0=$(k \"$s0\"); x=$?; echo DD_KEY_" + tag + " $x;", cmd.Text);
        Check.Contains("i=$(settings get --user 0 secure default_input_method) || return 1;", cmd.Text);
        // After COMMIT: identity again (REGUARD), then a new capture and its key must equal the first (STALE), then one change.
        Check.Contains($"if read -r -t 30 c && [ \"$c\" = \"COMMIT {nonce}\" ]; then if g; then " +
                       "if [ $e -eq 0 ] && [ $x -eq 0 ] && s1=$(dumpsys package com.demo.oem.analytics) && k1=$(k \"$s1\") && [ \"$k1\" = \"$k0\" ]; then echo DD_GO_" + tag + "; " +
                       "pm disable-user --user 0 com.demo.oem.analytics; echo DD_POST_" + tag + " $?;", cmd.Text);
        Check.Contains($"l=$(pm list packages --user 0); echo DD_LISTED_{tag} $? ", cmd.Text);
        Check.Contains($"else echo DD_STALE_{tag}; exit 6; fi; else echo DD_REGUARD_{tag}; exit 7; fi; else echo DD_ABORTED_{tag}; exit 5; fi; else echo DD_GUARD_MISMATCH_{tag}; exit 3; fi", cmd.Text);
        Check.Equal(2, System.Text.RegularExpressions.Regex.Matches(cmd.Text, "dumpsys package com.demo.oem.analytics\\)").Count, "one capture before READY, one after COMMIT");
        Check.True(cmd.Text.Length < 4000, "fits a v1 adb service request: " + cmd.Text.Length);
        Check.False(ShellCommand.IsAcceptable(cmd.Text), "not acceptable as a read");
        Check.False(DoctorDudu.Android.Read.ReadRegistry.TryRecogniseText(cmd.Text, out _), "not a registered read");

        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a;reboot", nonce, tag), "package injection");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp + "\" ; reboot ; \"", Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce, tag), "fingerprint injection");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s").ToUpperInvariant(), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce, tag), "salt");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), "$(id)", fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce, tag), "digest");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, "$(reboot)", ChangeVerb.SwitchOff, "com.demo.a", nonce, tag), "boot id");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", "x\"; reboot", tag), "nonce");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce, "DD_GO"), "tag");
        // Only enabled-state changes run through the template in this version (GPT 23).
        foreach (var held in new[] { ChangeVerb.Remove, ChangeVerb.PutBack, ChangeVerb.BlockBackground, ChangeVerb.BackgroundAllow, ChangeVerb.BackgroundDefault })
            Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, held, "com.demo.a", nonce, tag), held.ToString());

        foreach (var bad in new[]
        {
            cmd.Text + "; reboot",
            cmd.Text.Replace("disable-user", "disable", StringComparison.Ordinal),
            cmd.Text.Replace("pm disable-user --user 0", "pm uninstall --user 0", StringComparison.Ordinal),
            cmd.Text.Replace("pm disable-user --user 0", "pm uninstall -k --user 0", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user --user 0", "disable-user --user all", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user --user 0", "disable-user --user 10", StringComparison.Ordinal),
            cmd.Text.Replace("pm disable-user --user 0 com.demo.oem.analytics", "cmd appops set --user 0 com.demo.oem.analytics RUN_ANY_IN_BACKGROUND ignore", StringComparison.Ordinal),
            cmd.Text.Replace("\" ] && [", "\" ] || [", StringComparison.Ordinal),
            // The bounded, complete-line host decision stays mandatory and exact (DD-104).
            cmd.Text.Replace("read -r -t 30 c", "read -r c", StringComparison.Ordinal),
            cmd.Text.Replace("read -r -t 30 c && ", "read -r -t 30 c; ", StringComparison.Ordinal),
            cmd.Text.Replace("-t 30", "-t 3000", StringComparison.Ordinal),
            cmd.Text.Replace($"\"COMMIT {nonce}\"", "\"COMMIT\"", StringComparison.Ordinal),
            // The re-check after COMMIT (DD-103) cannot be dropped or weakened.
            cmd.Text.Replace(" && [ \"$k1\" = \"$k0\" ]", "", StringComparison.Ordinal),
            cmd.Text.Replace("if [ $e -eq 0 ] && [ $x -eq 0 ] && ", "if ", StringComparison.Ordinal),
            cmd.Text.Replace("then if g; then if [", "then if true; then if [", StringComparison.Ordinal),
            cmd.Text.Replace("k0=$(k \"$s0\")", "k0=$(k \"$(dumpsys package com.demo.oem.analytics)\")", StringComparison.Ordinal),
            cmd.Text.Replace("i=$(settings get --user 0 secure default_input_method) || return 1; ", "i=$(settings get --user 0 secure default_input_method); ", StringComparison.Ordinal),
            cmd.Text.Replace("else echo DD_REGUARD_" + tag + "; exit 7; fi; ", "fi; ", StringComparison.Ordinal),
            cmd.Text.Replace("lastUpdateTime)=", "lastUpdateTime|stopped)=", StringComparison.Ordinal),
            cmd.Text.Replace("a=$(settings get --user 0 secure enabled_accessibility_services) || return 1; ", "", StringComparison.Ordinal),
            cmd.Text.Replace("echo DD_A11Y_" + tag + "; printf '%s\\n' \"$a\"; ", "", StringComparison.Ordinal),
            cmd.Text.Replace("echo DD_STATE_END_" + tag + " $e", "echo DD_STATE_END_" + tag + " 0", StringComparison.Ordinal),
            // Frames keep one tag.
            cmd.Text.Replace("echo DD_GO_" + tag, "echo DD_GO_" + Hex("other")[..16], StringComparison.Ordinal),
            cmd.Text.Replace("s0=$(dumpsys package com.demo.oem.analytics)", "s0=$(dumpsys package com.demo.other)", StringComparison.Ordinal),
            cmd.Text.Replace("else echo DD_ABORTED_" + tag + "; exit 5; ", "", StringComparison.Ordinal),
            cmd.Text.Replace("; echo DD_POST_" + tag + " $?", "", StringComparison.Ordinal),
            cmd.Text.Replace(" && [ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"" + Boot + "\" ]", "", StringComparison.Ordinal),
        })
        {
            Check.False(bad == cmd.Text, "every mutation changes the text: " + bad);
            Check.False(GuardedCommand.Matches(bad), "matched: " + bad);
        }
    }

    [Test("G3")]
    public static async Task Switch_off_then_back_on_restores_the_exact_original_state_with_one_command_each()
    {
        using var rig = await Rig.StartAsync();
        Check.Equal(EnabledState.Enabled, rig.DeviceState("com.example.demo.weatherwidget"), "explicitly enabled before");

        var off = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Done, off.Kind, off.Message);
        Check.Equal(EnabledState.DisabledUser, rig.DeviceState("com.demo.oem.analytics"));
        Check.Equal(EnabledState.DisabledUser, rig.View.Apps.Single(a => a.PackageId == "com.demo.oem.analytics").State!.EnabledState, "view updated from read-back");

        var on = await rig.Do("com.demo.oem.analytics", DeviceAction.Restore);
        Check.Equal(ChangeResultKind.Done, on.Kind, on.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState("com.demo.oem.analytics"), "default restored, not 'enabled'");
        Check.Equal(2, rig.Server.ChangeCommands.Count, "exactly one command per change");

        var kinds = rig.Ws.Timeline(rig.View.Device.DeviceId).Select(e => e.Kind).Reverse().ToList();
        var first = kinds.IndexOf(RecordEventKind.ChangeRequested);
        Check.True(first >= 0 && kinds.IndexOf(RecordEventKind.ChangeDone) > first, "intent before outcome");
        Check.Equal(2, kinds.Count(k => k == RecordEventKind.ChangeDone));
    }

    private sealed class SpySender(Func<Task> atSend, IChangeSender inner) : IChangeSender
    {
        public async Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct)
        {
            await atSend();
            return await inner.SendAsync(source, order, ct);
        }
    }

    [Test("G3")]
    public static async Task The_intent_is_durably_recorded_before_anything_is_sent()
    {
        Rig? rig = null;
        var seen = false;
        rig = await Rig.StartAsync(new SpySender(() =>
        {
            // Open the record from a separate connection: the intent must already be on disk.
            using var other = new MedicalRecordStore(rig!.Dir.File("live.db"), TimeProvider.System);
            seen = other.PendingChanges(rig.View.Device.DeviceId).Any(p => p.PackageId == "com.demo.oem.analytics" && p.To == EnabledState.DisabledUser);
            return Task.CompletedTask;
        }, new ChangeSender()));
        using (rig)
        {
            var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
            Check.Equal(ChangeResultKind.Done, r.Kind, r.Message);
            Check.True(seen, "intent visible to another connection at send time");
        }
    }

    [Test("G3")]
    public static async Task A_different_box_behind_the_same_connection_is_refused_by_the_box_itself()
    {
        using var rig = await Rig.StartAsync();
        // Swapped after the fresh reads, just before the change: the box's own identity check refuses.
        rig.Server.BeforeGuardedChange = t => t.Device = DemoFleet.CreateBoxA() with { IdentitySeed = "another-box-same-model" };
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState("com.demo.oem.analytics"), "unchanged");
        Check.Equal(1, rig.Server.ChangeCommands.Count, "sent once, refused on the box, not retried");
    }

    [Test("DD-109")]
    public static async Task A_different_box_before_the_fresh_reads_gets_nothing_sent()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, DemoFleet.CreateBoxA() with { IdentitySeed = "another-box-same-model" });
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
        Check.Equal(0, rig.Server.ChangeCommands.Count, "every read proves its box, so the change was never built");
        // The session is over for good, even if the right box answers again (A -> B -> A).
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, DemoFleet.CreateBoxA());
        var scan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(scan.SessionEnded, "the view says the session ended");
        Check.True(scan.Apps.Count == 0 || scan.Apps.All(a => a.Status != ObservationStatus.Observed), "nothing from the disturbed session is stitched into a scan");
        Check.True(scan.Apps.SelectMany(a => a.Actions).All(a => !a.Available), "no change offered");
        Check.Equal(null, rig.Ws.RequestApproval(scan, "com.demo.oem.analytics", DeviceAction.Disable).Approval, "no plan can be issued");
    }

    [Test("DD-063")]
    public static async Task A_different_box_after_the_change_makes_the_result_unknown_not_done()
    {
        using var rig = await Rig.StartAsync();
        // The session is cut after the change, and another box answers the separate read-back.
        rig.Server.Fault = FakeFault.DropAfterChange;
        rig.Server.AfterGuardedChange = t => t.Device = DemoFleet.CreateBoxA() with { IdentitySeed = "another-box-same-model" };
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Unknown, r.Kind, "the read-back came from another box, so it proves nothing: " + r.Message);
        Check.Equal(1, rig.Server.ChangeCommands.Count, "not retried");
    }

    [Test("DD-064")]
    public static async Task A_state_change_between_the_fresh_read_and_the_command_is_caught_in_the_session()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.BeforeGuardedChange = t => t.Device = t.Device with
        {
            Packages = t.Device.Packages.Select(p => p.PackageId == "com.demo.oem.analytics" ? p with { State = EnabledState.DisabledUser } : p).ToList(),
        };
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Contains("changed just before", r.Message);
        Check.Equal(1, rig.Server.ChangeCommands.Count, "one session; the host saw the drift and did not commit");
        Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
    }

    private static void Mutate(FakeAdbServer.FakeTransport t, string pkg, Func<SimulatedPackage, SimulatedPackage> f) =>
        t.Device = t.Device with { Packages = t.Device.Packages.Select(p => p.PackageId == pkg ? f(p) : p).ToList() };

    [Test("DD-103")]
    public static async Task A_change_after_the_box_showed_its_state_is_caught_by_the_box_after_COMMIT()
    {
        const string Pkg = "com.demo.oem.analytics";
        // Each change happens after the box printed the state the host approved, so the host sends COMMIT;
        // the box's own re-check after COMMIT sees the difference and changes nothing (exit 6).
        foreach (var (what, change) in new (string, Action<FakeAdbServer.FakeTransport>)[]
        {
            ("state 0 -> 1", t => Mutate(t, Pkg, p => p with { State = EnabledState.Enabled })),
            ("version update", t => Mutate(t, Pkg, p => p with { VersionCode = p.VersionCode + 1 })),
            ("became the keyboard", t => t.InputMethod = Pkg + "/.Ime"),
            ("restart", t => t.Device = t.Device with { BootId = "00000000-0000-4000-8000-000000000001" }),
        })
        {
            using var rig = await Rig.StartAsync();
            rig.Server.WhileWaitingForCommit = change;
            var r = await rig.Do(Pkg, DeviceAction.Disable);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, what + ": " + r.Message);
            Check.True(rig.Server.GuardAnswers.Single().StartsWith("COMMIT ", StringComparison.Ordinal), what + ": the host committed on what it was shown");
            Check.True(rig.DeviceState(Pkg) != EnabledState.DisabledUser, what + ": the box did not change it");
            Check.Contains("before", rig.Ws.Timeline(rig.View.Device.DeviceId).First(e => e.Kind == RecordEventKind.ChangeNotMade).Summary + " before");
        }
    }

    [Test("DD-104")]
    public static async Task A_partial_or_wrong_reply_line_changes_nothing()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync(new ChangeSender { PartialReply = true });
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Contains("stopped waiting", r.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState(Pkg), "an unterminated COMMIT is not a COMMIT");
    }

    private static void SetState(Rig rig, string pkg, EnabledState state) =>
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with
        {
            Packages = rig.Server.Transport(rig.TransportId).Device.Packages.Select(p => p.PackageId == pkg ? p with { State = state } : p).ToList(),
        });

    [Test("DD-105")]
    public static async Task Approvals_are_one_shot_bound_to_what_was_seen_and_expire()
    {
        using var rig = await Rig.StartAsync();
        const string Pkg = "com.demo.oem.analytics";
        rig.Qualify(Pkg);

        // An offer the owner has not said Yes to does nothing, even called directly.
        var (offer, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, offer!, CancellationToken.None)).Kind, "not confirmed");
        // Used once only, and never after the owner said No.
        var (a, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        rig.Ws.Revoke(a!);
        Check.False(rig.Ws.Confirm(a!), "a revoked plan cannot be confirmed");
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, a!, CancellationToken.None)).Kind, "revoked");
        var b = rig.Approve(Pkg, DeviceAction.Disable)!;
        var forged = b with { Nonce = new string('a', 32) };
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, forged, CancellationToken.None)).Kind, "not issued by the workspace");
        var altered = b with { Action = DeviceAction.Remove };
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, altered, CancellationToken.None)).Kind, "altered after issue");
        var retargeted = b with { Target = EnabledState.Enabled };
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, retargeted, CancellationToken.None)).Kind, "target altered after issue");

        // Expired before the reads.
        var c = rig.Approve(Pkg, DeviceAction.Disable)!;
        rig.Clock.Now += Workspace.ApprovalLifetime + TimeSpan.FromSeconds(1);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, c, CancellationToken.None)).Kind, "expired");
        // A scan, a decision or the box's permission changing cancels plans issued before it.
        var d1 = rig.Approve(Pkg, DeviceAction.Disable)!;
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, d1, CancellationToken.None)).Kind, "a scan happened since");
        var (d2, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        rig.Ws.SetDecision(rig.View.Device.DeviceId, "com.demo.oem.updater", OwnerDecision.Keep);
        Check.False(rig.Ws.Confirm(d2!), "a decision changed while the question was open");
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent for any of them");

        // The real one, used once.
        rig.View = rig.Ws.Refresh(rig.View);
        var d = rig.Approve(Pkg, DeviceAction.Disable)!;
        var ok = await rig.Ws.ApplyChangeAsync(rig.View, d, CancellationToken.None);
        Check.Equal(ChangeResultKind.Done, ok.Kind, ok.Message);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(ok.View, d, CancellationToken.None)).Kind, "a replay of a used approval");
        Check.Equal(1, rig.Server.ChangeCommands.Count);
    }

    [Test("DD-105")]
    public static async Task A_plan_confirmed_before_a_restart_or_revoked_mid_session_is_not_committed()
    {
        const string Pkg = "com.demo.oem.analytics";
        // Revoked while the box is showing its state: the host withholds COMMIT.
        using (var rig = await Rig.StartAsync())
        {
            rig.Qualify(Pkg);
            var a = rig.Approve(Pkg, DeviceAction.Disable)!;
            rig.Server.WhileWaitingForCommit = _ => rig.Ws.Revoke(a);
            var r = await rig.Ws.ApplyChangeAsync(rig.View, a, CancellationToken.None);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
        }
        // Allow changes switched off while the box is showing its state.
        using (var rig = await Rig.StartAsync())
        {
            rig.Qualify(Pkg);
            var a = rig.Approve(Pkg, DeviceAction.Disable)!;
            var hooked = 0;
            rig.Server.WhileWaitingForCommit = _ => { hooked++; rig.Ws.Permissions.Set(rig.View.Device.DeviceId, false); };
            var r = await rig.Ws.ApplyChangeAsync(rig.View, a, CancellationToken.None);
            Check.Equal(1, hooked, "hook ran");
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
        }
        // Confirmed on boot A, the box restarts (boot B) before the change: the fresh reads end the session.
        using (var rig = await Rig.StartAsync())
        {
            rig.Qualify(Pkg);
            var a = rig.Approve(Pkg, DeviceAction.Disable)!;
            rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with { BootId = "00000000-0000-4000-8000-000000000002" });
            var r = await rig.Ws.ApplyChangeAsync(rig.View, a, CancellationToken.None);
            Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
            Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent");
            Check.Equal(EnabledState.Default, rig.DeviceState(Pkg));
        }
    }

    [Test("DD-082")]
    public static async Task An_approval_that_expires_while_the_box_shows_its_state_is_not_committed()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.WhileWaitingForCommit = _ => rig.Clock.Now += Workspace.ApprovalLifetime + TimeSpan.FromSeconds(1);
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal("ABORT", rig.Server.GuardAnswers.Single(), "the host withheld COMMIT");
        Check.Equal(EnabledState.Default, rig.DeviceState("com.demo.oem.analytics"));
    }

    [Test("DD-081")]
    public static async Task Exact_state_drift_is_caught_including_states_android_lists_alike()
    {
        // 0 DEFAULT seen; 1 ENABLED appears before the fresh read: same "enabled" list, different state -> blocked.
        using (var rig = await Rig.StartAsync())
        {
            const string Pkg = "com.demo.oem.analytics";
            rig.Qualify(Pkg);
            var a = rig.Approve(Pkg, DeviceAction.Disable)!;
            SetState(rig, Pkg, EnabledState.Enabled);
            var r = await rig.Ws.ApplyChangeAsync(rig.View, a, CancellationToken.None);
            Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
            Check.Equal(0, rig.Server.ChangeCommands.Count, "0 -> 1 before the fresh read");
        }
        // 0 -> 1 between the fresh read and the box showing its state: the host sees it in the session and sends ABORT.
        using (var rig = await Rig.StartAsync())
        {
            rig.Server.BeforeGuardedChange = t => Mutate(t, "com.demo.oem.analytics", p => p with { State = EnabledState.Enabled });
            var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
            Check.Equal(EnabledState.Enabled, rig.DeviceState("com.demo.oem.analytics"), "left as the other tool set it");
        }
        // 3 DISABLED_USER seen for a restore; 2 DISABLED appears in the session (both "disabled" to pm list): ABORT.
        using (var rig = await Rig.StartAsync())
        {
            Check.Equal(ChangeResultKind.Done, (await rig.Do("com.demo.oem.analytics", DeviceAction.Disable)).Kind);
            rig.Server.BeforeGuardedChange = t => Mutate(t, "com.demo.oem.analytics", p => p with { State = EnabledState.Disabled });
            var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Restore);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers[^1]);
        }
    }

    [Test("DD-106")]
    public static async Task An_app_updated_after_approval_is_not_changed_and_loses_its_qualification()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.BeforeGuardedChange = t => Mutate(t, Pkg, p => p with { VersionCode = p.VersionCode + 1 });
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal("ABORT", rig.Server.GuardAnswers.Single(), "the host saw a different version");
        var rescan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.False(rescan.Apps.Single(a => a.PackageId == Pkg).Actions.Single(a => a.Action == DeviceAction.Disable).Available,
            "the qualification was for the old version");
    }

    [Test("G3")]
    public static async Task Changed_firmware_blocks_before_anything_is_sent()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with { Fingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0002:user/release-keys" });
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
        Check.Contains("firmware", r.Message);
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent");
    }

    [Test("G3")]
    public static async Task Protected_unknown_and_remove_are_blocked_without_sending()
    {
        using var rig = await Rig.StartAsync();
        foreach (var (pkg, action) in new[]
        {
            ("com.demo.oem.updater", DeviceAction.Disable),          // protected
            ("com.example.demo.streamplayer", DeviceAction.Disable), // not in catalogue
            ("com.demo.oem.updater", DeviceAction.Remove),           // protected
            ("com.demo.oem.remoteconfig", DeviceAction.Remove),      // unknown built-in app
            ("com.demo.oem.analytics", DeviceAction.Restore),        // nothing to restore
        })
        {
            var r = await rig.Do(pkg, action);
            Check.Equal(ChangeResultKind.Blocked, r.Kind, $"{pkg} {action}: {r.Message}");
        }
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent");
        Check.False(rig.Ws.Timeline(rig.View.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeRequested), "no intents recorded");
    }

    [Test("DD-108")]
    public static async Task Lost_connection_after_the_change_is_unknown_then_only_observed_never_verified()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.Fault = FakeFault.DropAfterChange;
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        rig.Server.Fault = FakeFault.None;
        Check.Equal(ChangeResultKind.Unknown, r.Kind, "a separate read can never turn a broken session into a verified change: " + r.Message);
        Check.Equal(1, rig.Server.ChangeCommands.Count, "not resent");
        rig.Later();
        // An UNKNOWN ends the session (DD-118): a scan of the old session settles nothing; Find boxes starts a new one.
        var stale = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(stale.SessionEnded, "the old session is over");
        Check.False(rig.Ws.Timeline(stale.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeObserved), "nothing settled from it");
        var later = await rig.RediscoverAndScanAsync();
        Check.Contains("observed later", rig.Ws.Timeline(later.Device.DeviceId).First(e => e.Kind == RecordEventKind.ChangeObserved).Summary);
        var app = later.Apps.Single(a => a.PackageId == Pkg);
        Check.False(app.ExactRestoreKnown, "an observation is never the record an exact switch-back-on relies on");
        rig.View = later;
        rig.Qualify(Pkg);
        Check.False(rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Restore).Approval!.ExactRestore, "switching back on uses Android's default and says so");
    }

    [Test("G3")]
    public static async Task Lost_connection_right_after_commit_is_unknown_and_never_resent()
    {
        // COMMIT was sent, then the connection broke before the box acted. Doctor Dudu cannot know that it did not
        // act (a late completion is possible), so the result is UNKNOWN, never NotMade (DD-089).
        using var rig = await Rig.StartAsync();
        rig.Server.Fault = FakeFault.DropBeforeChange;
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        rig.Server.Fault = FakeFault.None;
        Check.Equal(ChangeResultKind.Unknown, r.Kind, r.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState("com.demo.oem.analytics"));
        Check.Equal(1, rig.Server.ChangeCommands.Count, "not resent");
    }

    private sealed class CrashAfterApplying(Rig rigRef) : IChangeSender
    {
        public Rig? Rig { get; set; } = rigRef;
        public async Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct)
        {
            await new ChangeSender().SendAsync(source, order, ct);
            throw new InvalidOperationException("app closed mid-change");
        }
    }

    [Test("DD-108")]
    public static async Task A_change_interrupted_by_a_crash_is_resolved_on_the_next_scan()
    {
        var sender = new CrashAfterApplying(null!);
        using var rig = await Rig.StartAsync(sender);
        await Check.ThrowsAsync<InvalidOperationException>(() => rig.Do("com.demo.oem.analytics", DeviceAction.Disable));
        Check.Equal(EnabledState.DisabledUser, rig.DeviceState("com.demo.oem.analytics"), "it did happen");
        var early = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.False(rig.Ws.Timeline(early.Device.DeviceId).Any(e => e.Kind is RecordEventKind.ChangeDone or RecordEventKind.ChangeObserved), "not settled right away: a late completion is still possible");
        rig.Later();
        var rescan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.False(rig.Ws.Timeline(rescan.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeDone), "never recorded as verified");
        var seen = rig.Ws.Timeline(rescan.Device.DeviceId).FirstOrDefault(e => e.Kind == RecordEventKind.ChangeObserved);
        Check.Contains("observed later", seen?.Summary ?? "");
    }

    [Test("DD-108")]
    public static async Task A_third_state_seen_later_is_a_conflict_and_blocks_further_changes()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.Fault = FakeFault.DropBeforeChange;
        Check.Equal(ChangeResultKind.Unknown, (await rig.Do(Pkg, DeviceAction.Disable)).Kind);
        rig.Server.Fault = FakeFault.None;
        SetState(rig, Pkg, EnabledState.Disabled); // neither 0 (before) nor 3 (requested)
        rig.Later();
        var a = await rig.RediscoverAndScanAsync();
        var b = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.Equal(1, rig.Ws.Timeline(b.Device.DeviceId).Count(e => e.Kind == RecordEventKind.ChangeObserved), "recorded once as a conflict");
        Check.Contains("Left unresolved", rig.Ws.Timeline(b.Device.DeviceId).First(e => e.Kind == RecordEventKind.ChangeObserved).Summary);
        rig.View = b;
        rig.Qualify(Pkg);
        Check.False(b.Apps.Single(x => x.PackageId == Pkg).Actions.Any(x => x.Available), "no further change until the owner resolves it");
    }

    [Test("DD-117")]
    public static async Task A_later_read_of_a_reinstalled_or_updated_app_settles_nothing()
    {
        const string Pkg = "com.demo.oem.analytics";
        foreach (var (what, change) in new (string, Func<SimulatedPackage, SimulatedPackage>)[]
        {
            ("reinstalled at the same version", p => p with { State = EnabledState.DisabledUser, InstallTime = "2026-11-29 18:00:00" }),
            ("updated", p => p with { State = EnabledState.DisabledUser, VersionCode = p.VersionCode + 7 }),
        })
        {
            using var rig = await Rig.StartAsync();
            rig.Server.Fault = FakeFault.DropBeforeChange;
            Check.Equal(ChangeResultKind.Unknown, (await rig.Do(Pkg, DeviceAction.Disable)).Kind, what);
            rig.Server.Fault = FakeFault.None;
            rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with
            {
                Packages = rig.Server.Transport(rig.TransportId).Device.Packages.Select(p => p.PackageId == Pkg ? change(p) : p).ToList(),
            });
            rig.Later();
            var later = await rig.RediscoverAndScanAsync();
            Check.False(rig.Ws.Timeline(later.Device.DeviceId).Any(e => e.Kind is RecordEventKind.ChangeObserved or RecordEventKind.ChangeDone), what + ": stays UNKNOWN");
        }
    }

    [Test("DD-117")]
    public static async Task An_exact_switch_back_on_is_only_for_the_same_install()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        SetState(rig, Pkg, EnabledState.Enabled);
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.Equal(ChangeResultKind.Done, (await rig.Do(Pkg, DeviceAction.Disable)).Kind);
        Check.True(rig.View.Apps.Single(a => a.PackageId == Pkg).ExactRestoreKnown, "the view after the change already knows the exact restore");
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(rig.View.Apps.Single(a => a.PackageId == Pkg).ExactRestoreKnown, "same install: exact restore known");
        // Reinstalled at the same version (new install time), still switched off: the old record no longer applies.
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with
        {
            Packages = rig.Server.Transport(rig.TransportId).Device.Packages.Select(p => p.PackageId == Pkg ? p with { InstallTime = "2026-11-29 18:00:00" } : p).ToList(),
        });
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.False(rig.View.Apps.Single(a => a.PackageId == Pkg).ExactRestoreKnown, "another install: not exact");
        rig.Qualify(Pkg);
        var plan = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Restore).Approval!;
        Check.False(plan.ExactRestore, "the plan says Android's default");
        Check.Equal(EnabledState.Default, plan.Target);
    }

    [Test("G3")]
    public static async Task Demo_boxes_can_never_be_changed()
    {
        using var dir = new TempDir();
        var sources = DemoFleet.CreateSources(TimeProvider.System, out _);
        using var ws = new Workspace(sources, dir.File("demo.db"), TimeProvider.System, null, new ChangeSender());
        var view = await ws.ScanAsync(sources[0].DeviceId, CancellationToken.None);
        Check.True(view.Apps.SelectMany(a => a.Actions).All(a => !a.Available), "no action offered");
        var (approval, why) = ws.RequestApproval(view, "com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(null, approval, "no approval can even be minted for a demo box: " + why);
    }

    [Test("G3")]
    public static async Task The_owner_must_confirm_and_saying_no_changes_nothing()
    {
        var server = new FakeAdbServer();
        var tid = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        using var dir = new TempDir();
        var client = new AdbHostClient(_ => ValueTask.FromResult(server.Connect()));
        var discovery = new LiveDiscovery(client, InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("ui"))), new MemoryEnrolment(addEverything: true));
        using var ws = new Workspace([], dir.File("ui.db"), TimeProvider.System, null, new ChangeSender());
        var answers = new Queue<bool>([]);
        Presentation.ChangeConfirmation? asked = null;
        var vm = new Presentation.MainViewModel(ws, discovery) { ConfirmChange = c => { asked = c; return answers.Dequeue(); } };
        await vm.InitializeAsync();
        for (var i = 0; i < 100 && vm.IsBusy; i++) await Task.Delay(20);
        var apps = vm.AppsPage;
        apps.SelectedFilter = apps.Filters.First(f => f.Filter == Presentation.AppFilter.All);
        var row = apps.Rows.First(r => r.PackageId == "com.demo.oem.analytics");

        // Every box starts read-only: nothing is offered or sent until the owner allows changes on it (DD-065).
        await vm.ChangeAsync(row, DeviceAction.Disable);
        Check.Equal(0, server.ChangeCommands.Count, "read-only box");
        answers = new Queue<bool>([true, false, true]);
        // A G4c qualification record for this app and version on this box and firmware (the production default qualifies nothing).
        var card = vm.Devices.First(d => !d.IsLgTv);
        ws.Permissions.Qualify(new Qualification(card.DeviceId, row.Item.DeviceBuild, QualifiedFeatures.SwitchOffOn, "com.demo.oem.analytics", row.Item.State!.VersionCode!.Value, "test"));
        Check.True(vm.SetChangesAllowed(card, true), "allowed after the owner confirms");
        row = apps.Rows.First(r => r.PackageId == "com.demo.oem.analytics");

        await vm.ChangeAsync(row, DeviceAction.Disable);
        Check.Contains("Switch off", asked!.Title);
        Check.Contains("What you lose", asked.Message);
        Check.Equal(0, server.ChangeCommands.Count, "No sends nothing");
        Check.Contains("Nothing was changed", vm.StatusText);

        await vm.ChangeAsync(row, DeviceAction.Disable);
        Check.Equal(1, server.ChangeCommands.Count, "Yes sends exactly one change");
        Check.Equal(EnabledState.DisabledUser, server.Transport(tid).Device.Packages.Single(p => p.PackageId == "com.demo.oem.analytics").State);
        Check.Contains("Switched off", vm.StatusText);
    }

    [Test("DD-106")]
    public static async Task Remove_put_back_background_and_cache_stay_held_until_their_own_lab_qualification()
    {
        using var rig = await Rig.StartAsync();
        var id = rig.View.Device.DeviceId;
        var build = rig.View.Device.Firmware.BuildFingerprint;
        foreach (var f in new[] { QualifiedFeatures.RemoveBuiltIn, QualifiedFeatures.UninstallOwnApps, QualifiedFeatures.Background, QualifiedFeatures.FreeCaches, QualifiedFeatures.All })
            Check.Throws<ArgumentException>(() => rig.Ws.Permissions.Qualify(new Qualification(id, build, f, "com.demo.oem.analytics", 1, "lab")), f.ToString());
        foreach (var (pkg, action) in new[]
        {
            ("com.demo.oem.analytics", DeviceAction.Remove),
            ("com.example.demo.streamplayer", DeviceAction.Remove),
            ("com.example.demo.streamplayer", DeviceAction.KeepOutOfBackground),
        })
            Check.Equal(ChangeResultKind.Blocked, (await rig.Do(pkg, action)).Kind, $"{pkg} {action}");
        Check.Contains("Not qualified", await rig.Ws.FreeAppCachesAsync(rig.View, CancellationToken.None));
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent");
    }

    [Test("DD-106")]
    public static async Task Qualifications_are_exact_and_never_borrowed()
    {
        using var rig = await Rig.StartAsync();
        var id = rig.View.Device.DeviceId;
        var build = rig.View.Device.Firmware.BuildFingerprint;
        const string Pkg = "com.demo.oem.analytics";
        var v = rig.View.Apps.Single(a => a.PackageId == Pkg).State!.VersionCode!.Value;
        bool Offered(DeviceView view, string pkg) => view.Apps.Single(a => a.PackageId == pkg).Actions.Single(a => a.Action == DeviceAction.Disable).Available;
        // Another app, another version, another firmware, another box: none of them unlock this app.
        rig.Ws.Permissions.Qualify(new Qualification(id, build, QualifiedFeatures.SwitchOffOn, "com.example.demo.streamplayer", 1, "lab"));
        rig.Ws.Permissions.Qualify(new Qualification(id, build, QualifiedFeatures.SwitchOffOn, Pkg, v + 1, "lab"));
        rig.Ws.Permissions.Qualify(new Qualification(id, build + ".2", QualifiedFeatures.SwitchOffOn, Pkg, v, "lab"));
        rig.Ws.Permissions.Qualify(new Qualification(Guid.NewGuid(), build, QualifiedFeatures.SwitchOffOn, Pkg, v, "lab"));
        Check.False(Offered(rig.Ws.Refresh(rig.View), Pkg), "nothing borrowed");
        Check.Throws<ArgumentException>(() => rig.Ws.Permissions.Qualify(new Qualification(id, build, QualifiedFeatures.SwitchOffOn | QualifiedFeatures.Background, Pkg, v, "lab")), "one feature per record");
        Check.Throws<ArgumentException>(() => rig.Ws.Permissions.Qualify(new Qualification(id, build, QualifiedFeatures.SwitchOffOn, Pkg, v, "")), "evidence required");
        rig.Ws.Permissions.Qualify(new Qualification(id, build, QualifiedFeatures.SwitchOffOn, Pkg, v, "lab"));
        Check.True(Offered(rig.Ws.Refresh(rig.View), Pkg), "the exact record");
    }

    [Test("G3")]
    public static async Task Check_for_update_opens_the_system_update_screen_on_the_right_box_and_changes_nothing()
    {
        using var rig = await Rig.StartAsync();
        var before = rig.Server.Transport(rig.TransportId).Device;
        var msg = await rig.Ws.OpenUpdateScreenAsync(rig.View, CancellationToken.None);
        Check.Contains("accepted the request to open System update", msg);
        Check.Equal(1, rig.Server.ScreenCommands.Count);
        Check.Contains("am start --user 0 -a android.settings.SYSTEM_UPDATE_SETTINGS", rig.Server.ScreenCommands[0]);
        Check.Equal(0, rig.Server.ChangeCommands.Count, "no change command");
        Check.True(ReferenceEquals(before, rig.Server.Transport(rig.TransportId).Device), "box untouched");

        // A box without a direct System update link: fall back to About.
        rig.Server.ScreenHandled = act => act != "android.settings.SYSTEM_UPDATE_SETTINGS";
        msg = await rig.Ws.OpenUpdateScreenAsync(rig.View, CancellationToken.None);
        Check.Contains("asked it to open About instead (look at the TV)", msg);
        Check.Contains("DEVICE_INFO_SETTINGS", rig.Server.ScreenCommands[^1]);

        // Another box behind the same connection: the box's own check refuses.
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, DemoFleet.CreateBoxB());
        rig.Server.ScreenHandled = _ => true;
        msg = await rig.Ws.OpenUpdateScreenAsync(rig.View, CancellationToken.None);
        Check.Contains("did not match", msg);
    }

    [Test("G3")]
    public static void Screen_command_is_one_exact_template()
    {
        var cmd = ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.SystemUpdate);
        Check.True(ScreenCommand.Matches(cmd.Text));
        Check.False(GuardedCommand.Matches(cmd.Text), "not a change");
        Check.False(ShellCommand.IsAcceptable(cmd.Text), "not a read");
        foreach (var bad in new[]
        {
            cmd.Text + "; reboot",
            cmd.Text.Replace("android.settings.SYSTEM_UPDATE_SETTINGS", "android.intent.action.VIEW -d http://x", StringComparison.Ordinal),
            cmd.Text.Replace("android.settings.SYSTEM_UPDATE_SETTINGS", "android.settings.FACTORY_RESET", StringComparison.Ordinal),
            cmd.Text.Replace("am start", "am broadcast", StringComparison.Ordinal),
        })
            Check.False(ScreenCommand.Matches(bad), bad);
        Check.True(ScreenCommand.Opened(0, "Starting: Intent { act=x }", ""));
        Check.False(ScreenCommand.Opened(1, "Starting: Intent { act=x }", "Error: Activity not started, unable to resolve Intent"));
    }

    [Test("G3")]
    public static async Task After_a_firmware_update_the_scan_says_so_and_lists_switch_offs_that_came_back()
    {
        using var rig = await Rig.StartAsync();
        Check.True(rig.View.FirmwareChanged is null, "first scan: nothing to compare");
        Check.Equal(ChangeResultKind.Done, (await rig.Do("com.demo.oem.analytics", DeviceAction.Disable)).Kind);

        var again = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(again.FirmwareChanged is null, "same firmware");

        // The update: new build, and it re-enabled the app.
        var d = rig.Server.Transport(rig.TransportId).Device;
        rig.Server.Transport(rig.TransportId).Device = d with
        {
            Fingerprint = "doctordudu/ddbox/ddbox:12/SP.DEMO.A/0002:user/release-keys",
            Packages = d.Packages.Select(p => p.PackageId == "com.demo.oem.analytics" ? p with { State = EnabledState.Default } : p).ToList(),
        };
        var updated = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(updated.FirmwareChanged is { } fc && fc.Undone.SequenceEqual(["com.demo.oem.analytics"]), "the switch-off that came back");
        Check.Equal("12/SP.DEMO.A/0002", FirmwareChange.BuildPart(updated.FirmwareChanged!.ToFingerprint));
        Check.True(rig.Ws.Timeline(updated.Device.DeviceId).Any(e => e.Summary.StartsWith("Firmware changed", StringComparison.Ordinal)), "in the record");

        var health = new DoctorDudu.Presentation.HealthPageViewModel();
        health.Load(updated, "ok");
        var fw = health.Cards.Single(c => c.Title == "Firmware");
        Check.Equal("Changed since last scan", fw.Status);
        health.SelectedCard = fw;
        Check.Contains("1 app you switched off or removed is back", health.Detail!.Summary);
        Check.Equal("com.demo.oem.analytics", health.Detail.List.Single().Note);
    }

    [Test("G3")]
    public static void Cache_and_app_info_commands_are_exact_templates()
    {
        var caches = ScreenCommand.FreeAppCaches(Hex("s"), Hex("d"), Fp, BootId);
        Check.Contains("then pm trim-caches 1000G; else", caches.Text);
        Check.False(ScreenCommand.MatchesFreeCaches(caches.Text.Replace("trim-caches 1000G", "clear com.demo.player", StringComparison.Ordinal)));
        Check.False(GuardedCommand.Matches(caches.Text) || ScreenCommand.Matches(caches.Text) || ShellCommand.IsAcceptable(caches.Text), "its own template only");

        var info = ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.AppInfo, 0, "com.demo.player");
        Check.Contains("am start --user 0 -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:com.demo.player;", info.Text);
        Check.Throws<ArgumentException>(() => ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.AppInfo, 0, "com.demo;reboot"));
        Check.Throws<ArgumentException>(() => ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.SystemUpdate, 0, "com.demo.player"));
    }

    [Test("DD-108")]
    public static async Task Keep_out_of_background_stays_held_back()
    {
        using var rig = await Rig.StartAsync();
        const string pkg = "com.example.demo.streamplayer";
        var app = rig.View.Apps.Single(a => a.PackageId == pkg);
        Check.True(app.BackgroundBlocked == false, "still read at scan");
        Check.False(app.Actions.Single(a => a.Action == DeviceAction.KeepOutOfBackground).Available, "not offered until app-op mode and inverse are in the guarded session");
    }

    [Test("G3")]
    public static async Task Protected_and_unknown_built_in_apps_cannot_be_kept_out_of_the_background()
    {
        using var rig = await Rig.StartAsync();
        foreach (var a in rig.View.Apps.Where(a => a.State is { Installed: true, IsSystem: true } && (a.Entry is null || a.Entry.Protected)))
            Check.False(a.Actions.Single(x => x.Action == DeviceAction.KeepOutOfBackground).Available, a.PackageId);
    }

    [Test("G3")]
    public static async Task Opening_an_apps_page_on_the_TV_still_works()
    {
        using var rig = await Rig.StartAsync();
        var open = await rig.Ws.OpenAppInfoAsync(rig.View, "com.example.demo.streamplayer", CancellationToken.None);
        Check.Contains("Clear cache with the remote", open);
        Check.Contains("-d package:com.example.demo.streamplayer", rig.Server.ScreenCommands[^1]);
        Check.Equal(0, rig.Server.ChangeCommands.Count);
    }


    [Test("DD-110")]
    public static async Task Without_the_change_module_nothing_is_opened_and_uncertain_navigation_is_never_called_a_failure()
    {
        // The strict read-only composition: no change module at all. Direct calls send nothing to the box.
        using (var rig = await Rig.StartAsync(sender: null))
        {
            var ws2 = new Workspace(rig.Ws.Sources, rig.Dir.File("ro.db"), TimeProvider.System);
            var view = await ws2.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
            Check.Contains("not available in this build", await ws2.OpenUpdateScreenAsync(view, CancellationToken.None));
            Check.Contains("cannot confirm which box", await ws2.OpenAppInfoAsync(view, "com.example.demo.streamplayer", CancellationToken.None));
            Check.Contains("Demo boxes cannot be changed", await ws2.FreeAppCachesAsync(view, CancellationToken.None));
            Check.Equal(0, rig.Server.ScreenCommands.Count + rig.Server.ChangeCommands.Count, "nothing sent");
            ws2.Dispose();
        }
        // A request that may have reached the box is "could not confirm", and nothing else is sent.
        using (var rig = await Rig.StartAsync(new UncertainScreens()))
        {
            var msg = await rig.Ws.OpenAppInfoAsync(rig.View, "com.example.demo.streamplayer", CancellationToken.None);
            Check.Contains("could not confirm whether the app's page opened", msg);
            Check.DoesNotContain("did not open", msg);
            var upd = await rig.Ws.OpenUpdateScreenAsync(rig.View, CancellationToken.None);
            Check.Contains("could not confirm", upd);
        }
    }

    private sealed class UncertainScreens : IChangeSender
    {
        public Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct) => Task.FromResult(new SendResult(SendVerdict.NotSent, "test"));
        public Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, string buildFingerprint, CancellationToken ct, string? packageId = null) =>
            Task.FromResult(new SendResult(SendVerdict.Uncertain, "connection problem"));
    }

    [Test("DD-118")]
    public static async Task A_boot_change_after_the_challenge_is_REGUARD_and_ends_the_session()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.WhileWaitingForCommit = t => t.Device = t.Device with { BootId = "00000000-0000-4000-8000-0000000000aa" };
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState(Pkg), "unchanged");
        Check.True(r.View.SessionEnded, "the session is over: Find boxes");
        rig.Server.WhileWaitingForCommit = null;
        Check.Equal(ChangeResultKind.Blocked, (await rig.Do(Pkg, DeviceAction.Disable)).Kind, "nothing more on that session");
        Check.Equal(1, rig.Server.ChangeCommands.Count, "no second guarded session");
    }

    [Test("DD-118")]
    public static async Task A_different_box_refusing_the_guard_ends_the_session()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.BeforeGuardedChange = t => t.Device = t.Device with { BootId = "00000000-0000-4000-8000-0000000000bb" };
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.True(r.View.SessionEnded, "session over");
    }

    [Test("DD-116")]
    public static async Task Stderr_or_an_implausible_listing_after_COMMIT_is_UNKNOWN_never_nothing_changed()
    {
        const string Pkg = "com.demo.oem.analytics";
        foreach (var (what, arrange) in new (string, Action<FakeAdbServer>)[]
        {
            ("stderr with STALE", s => { s.AfterRecheck = null; s.StderrAfterCommit = "warning: something\n"; s.WhileWaitingForCommit = t => t.InputMethod = Pkg + "/.Ime"; }),
            ("stderr with REGUARD", s => { s.StderrAfterCommit = "warning\n"; s.WhileWaitingForCommit = t => t.Device = t.Device with { BootId = "00000000-0000-4000-8000-0000000000cc" }; }),
            ("refused and listed zero times", s => { s.RefuseChange = "Error: refused"; s.ListedMatches = 0; }),
            ("stderr with a reported change", s => s.StderrAfterCommit = "warning\n"),
        })
        {
            using var rig = await Rig.StartAsync();
            arrange(rig.Server);
            var r = await rig.Do(Pkg, DeviceAction.Disable);
            Check.Equal(ChangeResultKind.Unknown, r.Kind, what + ": " + r.Message);
            Check.True(r.View.SessionEnded, what + ": session over");
        }
    }

    [Test("DD-116")]
    public static async Task Android_refusing_with_an_exact_read_back_is_declined_and_nothing_changed()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        rig.Server.RefuseChange = "Error: java.lang.SecurityException: refused";
        var r = await rig.Do(Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Contains("refused", r.Message);
        Check.False(r.View.SessionEnded, "a certain outcome keeps the session");
    }

    private static OneTestAuthorisation AuthFor(Rig rig, string pkg, DeviceAction action, EnabledState target, TimeSpan? life = null, long? version = null)
    {
        var st = rig.View.Apps.Single(a => a.PackageId == pkg).State!;
        return new OneTestAuthorisation(rig.View.Device.DeviceId, rig.View.Device.Firmware.BuildFingerprint, pkg, version ?? st.VersionCode!.Value, st.Install!.Fingerprint(),
            st.EnabledState, action, target, rig.Clock.GetUtcNow() + (life ?? TimeSpan.FromMinutes(30)), "first-test-lab");
    }

    private static async Task<ChangeResult> DoWithoutQualifying(Rig rig, string pkg, DeviceAction action)
    {
        rig.View = rig.Ws.Refresh(rig.View);
        var (approval, why) = rig.Ws.RequestApproval(rig.View, pkg, action);
        if (approval is null) return new ChangeResult(ChangeResultKind.Blocked, why, rig.View);
        if (!rig.Ws.Confirm(approval)) return new ChangeResult(ChangeResultKind.Blocked, "not confirmed", rig.View);
        var r = await rig.Ws.ApplyChangeAsync(rig.View, approval, CancellationToken.None);
        rig.View = r.View;
        return r;
    }

    [Test("DD-119")]
    public static async Task A_one_test_authorisation_allows_exactly_one_step_and_is_never_a_qualification()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        Check.Equal(ChangeResultKind.Blocked, (await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable)).Kind, "nothing without a qualification or an authorisation");

        rig.Ws.Permissions.AuthoriseOneTest(AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser));
        rig.View = rig.Ws.Refresh(rig.View);
        var app = rig.View.Apps.Single(a => a.PackageId == Pkg);
        Check.True(app.Actions.Single(a => a.Action == DeviceAction.Disable).Available, "the authorised step is offered");
        var off = await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Done, off.Kind, off.Message);
        Check.Equal(EnabledState.DisabledUser, rig.DeviceState(Pkg));
        Check.Equal(QualifiedFeatures.None, rig.Ws.Permissions.For(rig.View.Device.DeviceId, rig.View.Device.Firmware.BuildFingerprint, Pkg, app.State!.VersionCode), "a passed step is not a qualification");
        Check.False(rig.View.Apps.Single(a => a.PackageId == Pkg).Actions.Single(a => a.Action == DeviceAction.Restore).Available, "the inverse needs its own authorisation");

        // The inverse, separately authorised, to exactly the recorded state.
        rig.Ws.Permissions.AuthoriseOneTest(AuthFor(rig, Pkg, DeviceAction.Restore, EnabledState.Default));
        var on = await DoWithoutQualifying(rig, Pkg, DeviceAction.Restore);
        Check.Equal(ChangeResultKind.Done, on.Kind, on.Message);
        Check.Equal(EnabledState.Default, rig.DeviceState(Pkg));
        Check.Equal(ChangeResultKind.Blocked, (await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable)).Kind, "both authorisations are spent");
        Check.Equal(2, rig.Server.ChangeCommands.Count, "one guarded session per authorised step");
    }

    [Test("DD-119")]
    public static async Task An_authorisation_that_does_not_match_exactly_or_was_spent_allows_nothing()
    {
        const string Pkg = "com.demo.oem.analytics";
        using var rig = await Rig.StartAsync();
        foreach (var (what, auth) in new (string, OneTestAuthorisation)[]
        {
            ("another version", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser, version: 999)),
            ("another install", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser) with { InstallFingerprint = new string('a', 32) }),
            ("another firmware", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser) with { Build = "other/fp" }),
            ("another box", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser) with { DeviceId = Guid.NewGuid() }),
            ("another app", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser) with { PackageId = "com.demo.oem.screensaver" }),
            ("expired", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser, life: TimeSpan.FromSeconds(-1))),
            ("the other direction", AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser) with { Before = EnabledState.DisabledUser, Action = DeviceAction.Restore, Target = EnabledState.Default }),
        })
        {
            rig.Ws.Permissions.AuthoriseOneTest(auth);
            Check.Equal(ChangeResultKind.Blocked, (await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable)).Kind, what);
        }
        Check.Throws<ArgumentException>(() => rig.Ws.Permissions.AuthoriseOneTest(AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.Default)), "a switch-off leads to switched off");
        Check.Throws<ArgumentException>(() => rig.Ws.Permissions.AuthoriseOneTest(AuthFor(rig, Pkg, DeviceAction.Remove, EnabledState.Default)), "only switch off and on");
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing was sent");

        // Spent by an attempt that changed nothing (the box saw a change and refused): it cannot be retried.
        rig.Ws.Permissions.AuthoriseOneTest(AuthFor(rig, Pkg, DeviceAction.Disable, EnabledState.DisabledUser));
        rig.Server.WhileWaitingForCommit = t => t.InputMethod = Pkg + "/.Ime";
        Check.Equal(ChangeResultKind.NotMade, (await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable)).Kind, "STALE");
        rig.Server.WhileWaitingForCommit = null;
        rig.Server.Transport(rig.TransportId).InputMethod = "null";
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.Equal(ChangeResultKind.Blocked, (await DoWithoutQualifying(rig, Pkg, DeviceAction.Disable)).Kind, "spent");
        Check.Equal(1, rig.Server.ChangeCommands.Count);
    }
}
