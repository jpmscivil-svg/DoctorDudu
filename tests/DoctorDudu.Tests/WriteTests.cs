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

        /// <param name="allow">The owner has allowed changes on this box, with every feature qualified, so the mechanics can be tested.</param>
        public static async Task<Rig> StartAsync(IChangeSender? sender = null, SimulatedDevice? device = null, bool allow = true)
        {
            var rig = new Rig();
            rig.TransportId = rig.Server.Attach(device ?? DemoFleet.CreateBoxA(), "127.0.0.1:5555");
            var client = new AdbHostClient(_ => ValueTask.FromResult(rig.Server.Connect()));
            var secret = InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("g3-tests")));
            var found = await new LiveDiscovery(client, secret, new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
            rig.Ws = new Workspace(found.Sources, rig.Dir.File("live.db"), rig.Clock, null, sender ?? new ChangeSender());
            if (allow) rig.Ws.Permissions.Set(found.Sources[0].DeviceId, true);
            rig.View = await rig.Ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
            // The mechanics are tested with every kind of change qualified on this box and firmware (production default: none).
            if (allow) rig.Ws.Permissions.Qualify(new Qualification(rig.View.Device.DeviceId, rig.View.Device.Firmware.BuildFingerprint, QualifiedFeatures.All));
            rig.View = rig.Ws.Refresh(rig.View);
            return rig;
        }

        public EnabledState DeviceState(string pkg) => Server.Transport(TransportId).Device.Packages.Single(p => p.PackageId == pkg).State;

        /// <summary>The owner's path: qualify this app here (a G4c record), mint the one-shot approval, apply it.</summary>
        public async Task<ChangeResult> Do(string pkg, DeviceAction action)
        {
            Ws.Permissions.Qualify(new Qualification(View.Device.DeviceId, View.Device.Firmware.BuildFingerprint, QualifiedFeatures.All, pkg));
            View = Ws.Refresh(View);
            var (approval, why) = Ws.RequestApproval(View, pkg, action);
            if (approval is null) return new ChangeResult(ChangeResultKind.Blocked, why, View);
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

    [Test("G3")]
    public static void Guarded_command_is_one_exact_template_and_rejects_injection()
    {
        var fp = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0001:user/release-keys";
        const string Boot = "5b1f0c2e-0d4a-4c9e-9f00-0123456789ab";
        var nonce = Hex("n")[..32];
        var cmd = GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.oem.analytics", nonce);
        Check.True(GuardedCommand.Matches(cmd.Text), "matches its own pattern");
        Check.Contains($"[ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"{Boot}\" ]; then echo DD_STATE; dumpsys package com.demo.oem.analytics; echo DD_READY; read -r c; " +
                       $"if [ \"$c\" = \"COMMIT {nonce}\" ]; then pm disable-user --user 0 com.demo.oem.analytics; echo DD_POST $?; echo DD_AFTER; dumpsys package com.demo.oem.analytics; " +
                       "echo DD_LISTED; pm list packages --user 0 -u | grep -cxF package:com.demo.oem.analytics; else echo DD_ABORTED; exit 5; fi; else echo DD_GUARD_MISMATCH; exit 3; fi", cmd.Text);
        Check.False(ShellCommand.IsAcceptable(cmd.Text), "not acceptable as a read");
        Check.False(DoctorDudu.Android.Read.ReadRegistry.TryRecogniseText(cmd.Text, out _), "not a registered read");

        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a;reboot", nonce), "package injection");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp + "\" ; reboot ; \"", Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce), "fingerprint injection");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s").ToUpperInvariant(), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce), "salt");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), "$(id)", fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", nonce), "digest");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, "$(reboot)", ChangeVerb.SwitchOff, "com.demo.a", nonce), "boot id");
        Check.Throws<ArgumentException>(() => GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.SwitchOff, "com.demo.a", "x\"; reboot"), "nonce");

        foreach (var bad in new[]
        {
            cmd.Text + "; reboot",
            cmd.Text.Replace("disable-user", "disable", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user --user 0", "uninstall -k --user 0", StringComparison.Ordinal),
            cmd.Text.Replace("pm disable-user --user 0", "pm uninstall", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user --user 0", "uninstall --user all", StringComparison.Ordinal),
            cmd.Text.Replace("pm disable-user", "pm install", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user", "clear", StringComparison.Ordinal),
            cmd.Text.Replace("disable-user --user 0", "disable-user --user 10", StringComparison.Ordinal),
            cmd.Text.Replace("else echo DD_GUARD_MISMATCH; exit 3;", "else", StringComparison.Ordinal),
            cmd.Text.Replace("\" ] && [", "\" ] || [", StringComparison.Ordinal),
            // The host decision must stay mandatory and exact (DD-081/082).
            cmd.Text.Replace("read -r c; ", "", StringComparison.Ordinal),
            cmd.Text.Replace($"\"COMMIT {nonce}\"", "\"COMMIT\"", StringComparison.Ordinal),
            cmd.Text.Replace($"[ \"$c\" = \"COMMIT {nonce}\" ]", "true", StringComparison.Ordinal),
            cmd.Text.Replace("dumpsys package com.demo.oem.analytics; echo DD_READY", "dumpsys package com.demo.other; echo DD_READY", StringComparison.Ordinal),
            cmd.Text.Replace("else echo DD_ABORTED; exit 5; ", "", StringComparison.Ordinal),
            cmd.Text.Replace("; echo DD_POST $?", "", StringComparison.Ordinal),
            cmd.Text.Replace($" && [ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"{Boot}\" ]", "", StringComparison.Ordinal),
        })
            Check.False(GuardedCommand.Matches(bad), "matched: " + bad);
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

    [Test("DD-063")]
    public static async Task A_different_box_before_the_fresh_reads_gets_nothing_sent()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, DemoFleet.CreateBoxA() with { IdentitySeed = "another-box-same-model" });
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
        Check.Equal(0, rig.Server.ChangeCommands.Count, "every read proves its box, so the change was never built");
        var scan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(scan.Apps.Count == 0 || scan.Apps.All(a => a.Status != ObservationStatus.Observed), "a scan of the other box shows none of its data as this box's");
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
        Check.Contains("changed on the box", r.Message);
        Check.Equal(1, rig.Server.ChangeCommands.Count, "one session; the host saw the drift and did not commit");
        Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
    }

    private static void SetState(Rig rig, string pkg, EnabledState state) =>
        rig.Server.ReplaceDeviceBehindTransport(rig.TransportId, rig.Server.Transport(rig.TransportId).Device with
        {
            Packages = rig.Server.Transport(rig.TransportId).Device.Packages.Select(p => p.PackageId == pkg ? p with { State = state } : p).ToList(),
        });

    [Test("DD-082")]
    public static async Task Approvals_are_one_shot_bound_to_what_was_seen_and_expire()
    {
        using var rig = await Rig.StartAsync();
        const string Pkg = "com.demo.oem.analytics";
        rig.Ws.Permissions.Qualify(new Qualification(rig.View.Device.DeviceId, rig.View.Device.Firmware.BuildFingerprint, QualifiedFeatures.All, Pkg));
        rig.View = rig.Ws.Refresh(rig.View);

        // Used once only, and never after the owner said No.
        var (a, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        rig.Ws.Revoke(a!);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, a!, CancellationToken.None)).Kind, "revoked");
        var (b, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        var forged = b! with { Nonce = new string('a', 32) };
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, forged, CancellationToken.None)).Kind, "not issued by the workspace");
        var altered = b! with { Action = DeviceAction.Remove };
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, altered, CancellationToken.None)).Kind, "altered after issue");

        // Expired before the reads.
        var (c, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        rig.Clock.Now += Workspace.ApprovalLifetime + TimeSpan.FromSeconds(1);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(rig.View, c!, CancellationToken.None)).Kind, "expired");
        Check.Equal(0, rig.Server.ChangeCommands.Count, "nothing sent for any of them");

        // ABA: the app went 0 -> 3 -> 0 while the owner looked; the approval is still for the exact state seen, used once.
        var (d, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
        var ok = await rig.Ws.ApplyChangeAsync(rig.View, d!, CancellationToken.None);
        Check.Equal(ChangeResultKind.Done, ok.Kind, ok.Message);
        Check.Equal(ChangeResultKind.Blocked, (await rig.Ws.ApplyChangeAsync(ok.View, d!, CancellationToken.None)).Kind, "a replay of a used approval");
        Check.Equal(1, rig.Server.ChangeCommands.Count);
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
            rig.Ws.Permissions.Qualify(new Qualification(rig.View.Device.DeviceId, rig.View.Device.Firmware.BuildFingerprint, QualifiedFeatures.All, Pkg));
            rig.View = rig.Ws.Refresh(rig.View);
            var (a, _) = rig.Ws.RequestApproval(rig.View, Pkg, DeviceAction.Disable);
            SetState(rig, Pkg, EnabledState.Enabled);
            var r = await rig.Ws.ApplyChangeAsync(rig.View, a!, CancellationToken.None);
            Check.Equal(ChangeResultKind.Blocked, r.Kind, r.Message);
            Check.Equal(0, rig.Server.ChangeCommands.Count, "0 -> 1 before the fresh read");
        }
        // 0 -> 1 between the fresh read and the box showing its state: the host sees it in the session and sends ABORT.
        using (var rig = await Rig.StartAsync())
        {
            rig.Server.BeforeGuardedChange = t => t.Device = t.Device with
            {
                Packages = t.Device.Packages.Select(p => p.PackageId == "com.demo.oem.analytics" ? p with { State = EnabledState.Enabled } : p).ToList(),
            };
            var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers.Single());
            Check.Equal(EnabledState.Enabled, rig.DeviceState("com.demo.oem.analytics"), "left as the other tool set it");
        }
        // 3 DISABLED_USER seen for a restore; 2 DISABLED appears in the session (both "disabled" to pm list): ABORT.
        using (var rig = await Rig.StartAsync())
        {
            Check.Equal(ChangeResultKind.Done, (await rig.Do("com.demo.oem.analytics", DeviceAction.Disable)).Kind);
            rig.Server.BeforeGuardedChange = t => t.Device = t.Device with
            {
                Packages = t.Device.Packages.Select(p => p.PackageId == "com.demo.oem.analytics" ? p with { State = EnabledState.Disabled } : p).ToList(),
            };
            var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Restore);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal("ABORT", rig.Server.GuardAnswers[^1]);
        }
    }

    [Test("DD-081")]
    public static async Task An_app_updated_or_reinstalled_after_approval_is_not_changed()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.BeforeGuardedChange = t => t.Device = t.Device with
        {
            Packages = t.Device.Packages.Select(p => p.PackageId == "com.example.demo.streamplayer" ? p with { VersionCode = p.VersionCode + 1 } : p).ToList(),
        };
        var r = await rig.Do("com.example.demo.streamplayer", DeviceAction.Remove);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.True(rig.Server.Transport(rig.TransportId).Device.Packages.Any(p => p.PackageId == "com.example.demo.streamplayer"), "still installed");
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

    [Test("G3")]
    public static async Task Lost_connection_after_the_change_is_confirmed_by_read_back_and_never_resent()
    {
        using var rig = await Rig.StartAsync();
        rig.Server.Fault = FakeFault.DropAfterChange;
        var r = await rig.Do("com.demo.oem.analytics", DeviceAction.Disable);
        rig.Server.Fault = FakeFault.None;
        Check.Equal(ChangeResultKind.Done, r.Kind, r.Message);
        Check.Equal(1, rig.Server.ChangeCommands.Count, "not resent");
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

    [Test("G3")]
    public static async Task A_change_interrupted_by_a_crash_is_resolved_on_the_next_scan()
    {
        var sender = new CrashAfterApplying(null!);
        using var rig = await Rig.StartAsync(sender);
        await Check.ThrowsAsync<InvalidOperationException>(() => rig.Do("com.demo.oem.analytics", DeviceAction.Disable));
        Check.Equal(EnabledState.DisabledUser, rig.DeviceState("com.demo.oem.analytics"), "it did happen");
        var early = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.False(rig.Ws.Timeline(early.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeDone), "not settled right away: a late completion is still possible");
        rig.Later();
        var rescan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        var done = rig.Ws.Timeline(rescan.Device.DeviceId).FirstOrDefault(e => e.Kind == RecordEventKind.ChangeDone);
        Check.Contains("observed later", done?.Summary ?? "");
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
        // A G4c qualification record for this app on this box and firmware (the production default qualifies nothing).
        var card = vm.Devices.First(d => !d.IsLgTv);
        ws.Permissions.Qualify(new Qualification(card.DeviceId, row.Item.DeviceBuild, QualifiedFeatures.SwitchOffOn, "com.demo.oem.analytics"));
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

    [Test("G3")]
    public static async Task Remove_then_put_back_a_built_in_app_and_uninstall_your_own_app()
    {
        using var rig = await Rig.StartAsync();
        var gone = await rig.Do("com.demo.oem.analytics", DeviceAction.Remove);
        Check.Equal(ChangeResultKind.Done, gone.Kind, gone.Message);
        Check.False(rig.Server.Transport(rig.TransportId).Device.Packages.Single(p => p.PackageId == "com.demo.oem.analytics").Installed, "removed for the user");
        Check.True(rig.View.Apps.Single(a => a.PackageId == "com.demo.oem.analytics").State is { Installed: false }, "still listed, as removed");
        Check.False(rig.View.Apps.Single(a => a.PackageId == "com.demo.oem.analytics").Actions.Single(a => a.Action == DeviceAction.Disable).Available, "no switch off once removed");

        var back = await rig.Do("com.demo.oem.analytics", DeviceAction.Restore);
        Check.Equal(ChangeResultKind.Done, back.Kind, back.Message);
        Check.True(rig.Server.Transport(rig.TransportId).Device.Packages.Single(p => p.PackageId == "com.demo.oem.analytics").Installed, "put back");
        Check.Contains("cmd package install-existing --user 0 com.demo.oem.analytics", rig.Server.ChangeCommands[^1]);

        var mine = await rig.Do("com.example.demo.streamplayer", DeviceAction.Remove);
        Check.Equal(ChangeResultKind.Done, mine.Kind, mine.Message);
        Check.Contains("Play Store", mine.Message);
        Check.False(rig.View.Apps.Any(a => a.PackageId == "com.example.demo.streamplayer"), "an uninstalled app of yours is gone from the list");
        Check.Equal(3, rig.Server.ChangeCommands.Count, "one command each, never repeated");
        Check.True(rig.Server.ChangeCommands.Take(1).Single().Contains("pm uninstall --user 0 com.demo.oem.analytics", StringComparison.Ordinal), "always for one user");

        var rescan = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(rescan.Apps.Single(a => a.PackageId == "com.demo.oem.analytics").State is { Installed: true }, "rescan agrees");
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
        Check.Contains("About is open on the TV", msg);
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
    public static void Background_and_cache_commands_are_exact_templates()
    {
        var fp = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0001:user/release-keys";
        const string Boot = "5b1f0c2e-0d4a-4c9e-9f00-0123456789ab";
        var nonce = Hex("n")[..32];
        var block = GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.BlockBackground, "com.demo.player", nonce);
        Check.Contains("then cmd appops set --user 0 com.demo.player RUN_ANY_IN_BACKGROUND ignore; echo DD_POST $?;", block.Text);
        Check.DoesNotContain("force-stop", block.Text, "nothing is stopped (DD-069)");
        Check.True(GuardedCommand.Matches(GuardedCommand.Build(Hex("s"), Hex("d"), fp, Boot, ChangeVerb.BackgroundDefault, "com.demo.player", nonce).Text));
        foreach (var bad in new[]
        {
            block.Text.Replace("RUN_ANY_IN_BACKGROUND ignore;", "RUN_ANY_IN_BACKGROUND ignore && am force-stop --user 0 com.demo.player;", StringComparison.Ordinal),
            block.Text.Replace("RUN_ANY_IN_BACKGROUND", "WAKE_LOCK", StringComparison.Ordinal),
            block.Text.Replace(" ignore;", " deny;", StringComparison.Ordinal),
            block.Text.Replace("ignore; echo", "ignore && reboot; echo", StringComparison.Ordinal),
            block.Text.Replace("--user 0 com.demo.player RUN", "--user all com.demo.player RUN", StringComparison.Ordinal),
        })
            Check.False(GuardedCommand.Matches(bad), bad);

        var caches = ScreenCommand.FreeAppCaches(Hex("s"), Hex("d"), Fp, BootId);
        Check.Contains("then pm trim-caches 1000G; else", caches.Text);
        Check.False(ScreenCommand.MatchesFreeCaches(caches.Text.Replace("trim-caches 1000G", "clear com.demo.player", StringComparison.Ordinal)));
        Check.False(GuardedCommand.Matches(caches.Text) || ScreenCommand.Matches(caches.Text) || ShellCommand.IsAcceptable(caches.Text), "its own template only");

        var info = ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.AppInfo, 0, "com.demo.player");
        Check.Contains("am start --user 0 -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:com.demo.player;", info.Text);
        Check.Throws<ArgumentException>(() => ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.AppInfo, 0, "com.demo;reboot"));
        Check.Throws<ArgumentException>(() => ScreenCommand.Build(Hex("s"), Hex("d"), Fp, BootId, DeviceScreen.SystemUpdate, 0, "com.demo.player"));
    }

    [Test("G3")]
    public static async Task Keep_out_of_background_is_confirmed_by_read_back_and_undone_to_the_exact_previous_mode()
    {
        using var rig = await Rig.StartAsync();
        const string pkg = "com.example.demo.streamplayer";
        var app = rig.View.Apps.Single(a => a.PackageId == pkg);
        Check.True(app.BackgroundBlocked == false, "read at scan");
        Check.True(app.Actions.Single(a => a.Action == DeviceAction.KeepOutOfBackground).Available, app.Actions.Single(a => a.Action == DeviceAction.KeepOutOfBackground).Reason);

        var r = await rig.Do(pkg, DeviceAction.KeepOutOfBackground);
        Check.Equal(ChangeResultKind.Done, r.Kind, r.Message);
        Check.True(rig.Server.Transport(rig.TransportId).Device.BackgroundBlocked.Contains(pkg), "on the box");
        Check.True(rig.View.Apps.Single(a => a.PackageId == pkg).BackgroundBlocked == true, "shown at once");
        Check.DoesNotContain("force-stop", rig.Server.ChangeCommands[^1], "only the setting changes (DD-069)");

        var again = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        Check.True(again.Apps.Single(a => a.PackageId == pkg).BackgroundBlocked == true, "a fresh scan agrees");
        Check.Equal(ChangeResultKind.Blocked, (await rig.Do(pkg, DeviceAction.KeepOutOfBackground)).Kind, "not twice");

        r = await rig.Do(pkg, DeviceAction.AllowBackground);
        Check.Equal(ChangeResultKind.Done, r.Kind, r.Message);
        Check.Contains("RUN_ANY_IN_BACKGROUND default", rig.Server.ChangeCommands[^1], "back to the mode it had before");
        Check.False(rig.Server.Transport(rig.TransportId).Device.BackgroundBlocked.Contains(pkg));
        var kinds = rig.Ws.Timeline(rig.View.Device.DeviceId).Select(e => e.Summary).ToList();
        Check.True(kinds.Count(k => k.StartsWith("Requested: restrict background activity", StringComparison.Ordinal)) == 1, "intent on the record");
    }

    [Test("G3")]
    public static async Task Protected_and_unknown_built_in_apps_cannot_be_kept_out_of_the_background()
    {
        using var rig = await Rig.StartAsync();
        foreach (var a in rig.View.Apps.Where(a => a.State is { Installed: true, IsSystem: true } && (a.Entry is null || a.Entry.Protected)))
            Check.False(a.Actions.Single(x => x.Action == DeviceAction.KeepOutOfBackground).Available, a.PackageId);
    }

    [Test("G3")]
    public static async Task Free_up_app_cache_measures_free_space_and_is_recorded()
    {
        using var rig = await Rig.StartAsync();
        var msg = await rig.Ws.FreeAppCachesAsync(rig.View, CancellationToken.None);
        Check.Contains("Android accepted the request to trim app caches. Free space went up by 100 MB", msg);
        Check.Equal(1, rig.Server.ChangeCommands.Count);
        Check.True(rig.Ws.Timeline(rig.View.Device.DeviceId).Any(e => e.Kind == RecordEventKind.Maintenance), "on the record");

        var open = await rig.Ws.OpenAppInfoAsync(rig.View, "com.example.demo.streamplayer", CancellationToken.None);
        Check.Contains("Clear cache with the remote", open);
        Check.Contains("-d package:com.example.demo.streamplayer", rig.Server.ScreenCommands[^1]);
    }
}
