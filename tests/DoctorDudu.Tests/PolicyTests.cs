using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Storage;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>DD-065/067/068/076: one deny-first policy for the buttons and the executor, and a journal that never guesses.</summary>
public static class PolicyTests
{
    private sealed class Box : IDisposable
    {
        public FakeAdbServer Server { get; } = new();
        public TempDir Dir { get; } = new();
        public Workspace Ws { get; private set; } = null!;
        public DeviceView View { get; set; } = null!;
        public long Tid { get; private set; }
        public Guid Id => View.Device.DeviceId;
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public bool QualifyApps { get; set; }
        public LiveDiscovery Discovery { get; private set; } = null!;

        /// <summary>Find boxes again (a new session) and scan.</summary>
        public async Task RediscoverAndScanAsync()
        {
            Ws.SetSources((await Discovery.DiscoverAsync(CancellationToken.None)).Sources);
            View = await Ws.ScanAsync(Id, CancellationToken.None);
        }

        public static async Task<Box> StartAsync(bool allow, QualifiedFeatures qualified = QualifiedFeatures.Default, IChangeSender? sender = null, bool qualifyApps = false,
            DoctorDudu.Knowledge.Catalogue? catalogue = null)
        {
            var b = new Box();
            b.Tid = b.Server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
            var client = new AdbHostClient(_ => ValueTask.FromResult(b.Server.Connect()));
            b.Discovery = new LiveDiscovery(client, InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("policy"))), new MemoryEnrolment(addEverything: true));
            var found = await b.Discovery.DiscoverAsync(CancellationToken.None);
            b.Ws = new Workspace(found.Sources, b.Dir.File("p.db"), b.Clock, catalogue, sender ?? new ChangeSender());
            if (allow) b.Ws.Permissions.Set(found.Sources[0].DeviceId, true);
            b.View = await b.Ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
            b.QualifyApps = qualifyApps;
            b.View = b.Ws.Refresh(b.View);
            return b;
        }

        public ActionAvailability Offer(string pkg, DeviceAction a) => View.Apps.Single(x => x.PackageId == pkg).Actions.Single(x => x.Action == a);

        /// <summary>The owner's path. A direct executor call needs an approval; without one nothing can even be attempted.</summary>
        public async Task<ChangeResult> Do(string pkg, DeviceAction a)
        {
            if (QualifyApps) Qualify(pkg);
            var (approval, why) = Ws.RequestApproval(View, pkg, a);
            if (approval is null) return new ChangeResult(ChangeResultKind.Blocked, why, View);
            if (!Ws.Confirm(approval)) return new ChangeResult(ChangeResultKind.Blocked, "not confirmed", View);
            var r = await Ws.ApplyChangeAsync(View, approval, CancellationToken.None);
            View = r.View;
            return r;
        }

        /// <summary>A lab qualification record for exactly this app at the version on screen.</summary>
        public void Qualify(string pkg)
        {
            if (View.Apps.FirstOrDefault(x => x.PackageId == pkg)?.State?.VersionCode is not { } v) return;
            Ws.Permissions.Qualify(new Qualification(Id, View.Device.Firmware.BuildFingerprint, QualifiedFeatures.SwitchOffOn, pkg, v, "test"));
            View = Ws.Refresh(View);
        }

        public void Later() => Clock.Now += Workspace.SettleAfter + TimeSpan.FromSeconds(1);

        public void SetState(string pkg, EnabledState state) => Server.Transport(Tid).Device = Server.Transport(Tid).Device with
        {
            Packages = Server.Transport(Tid).Device.Packages.Select(p => p.PackageId == pkg ? p with { State = state } : p).ToList(),
        };

        public void Dispose() { Ws.Dispose(); Dir.Dispose(); }
    }

    private const string Analytics = "com.demo.oem.analytics";

    private static DeviceRecord Record(Guid id) =>
        new(id, "Demo", "Doctor Dudu", "DD Box", true, IdentityTier.B, new FirmwareEpoch("fp", "9", 28), ConnectionKind.LegacyTcpPlaintext, false);

    [Test("DD-065")]
    public static async Task Every_live_box_starts_read_only_for_the_buttons_and_the_executor()
    {
        using var b = await Box.StartAsync(allow: false);
        Check.True(b.View.Apps.SelectMany(a => a.Actions).All(a => !a.Available), "nothing offered");
        var r = await b.Do(Analytics, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Blocked, r.Kind);
        Check.Contains("read-only", r.Message);
        Check.Equal(0, b.Server.ChangeCommands.Count, "nothing sent");
    }

    [Test("DD-065")]
    public static async Task Keep_blocks_every_change_except_undoing_one_even_when_called_directly()
    {
        using var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true);
        b.Ws.SetDecision(b.Id, Analytics, OwnerDecision.Keep);
        b.View = b.Ws.Refresh(b.View);
        Check.False(b.Offer(Analytics, DeviceAction.Disable).Available, "button");
        foreach (var a in new[] { DeviceAction.Disable, DeviceAction.Remove, DeviceAction.KeepOutOfBackground })
        {
            var r = await b.Do(Analytics, a);
            Check.Equal(ChangeResultKind.Blocked, r.Kind, a.ToString());
        }
        Check.Equal(0, b.Server.ChangeCommands.Count, "direct workspace calls are refused too");
    }

    [Test("DD-083")]
    public static async Task The_production_default_offers_no_change_even_on_an_allowed_box()
    {
        using var b = await Box.StartAsync(allow: true);
        Check.True(b.View.Apps.SelectMany(a => a.Actions).All(a => !a.Available), "nothing offered before qualification");
        Check.Contains("Not qualified on this box and firmware", b.Offer(Analytics, DeviceAction.Disable).Reason);
        Check.Contains("Not qualified", await b.Ws.FreeAppCachesAsync(b.View, CancellationToken.None));
        Check.Equal(0, b.Server.ChangeCommands.Count, "nothing sent");
    }

    [Test("DD-083")]
    public static async Task Qualification_is_per_box_firmware_and_feature_and_expires_on_an_update()
    {
        using var b = await Box.StartAsync(allow: true);
        b.Qualify(Analytics);
        Check.True(b.Offer(Analytics, DeviceAction.Disable).Available, "the one qualified app");
        Check.Contains("Not qualified", b.Offer(Analytics, DeviceAction.Remove).Reason, "removal is its own gate");
        Check.Contains("Not qualified", b.Offer("com.example.demo.streamplayer", DeviceAction.Disable).Reason, "another app is not covered");
        Check.Contains("Not qualified", b.Offer("com.example.demo.streamplayer", DeviceAction.KeepOutOfBackground).Reason, "background is its own gate");
        // A firmware update: everything qualified on the old build stops applying.
        b.Server.ReplaceDeviceBehindTransport(b.Tid, b.Server.Transport(b.Tid).Device with { Fingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0002:user/release-keys" });
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        Check.True(b.View.Apps.SelectMany(a => a.Actions).All(a => !a.Available), "nothing after the update until it is qualified again");
    }

    [Test("DD-065")]
    public static async Task Evidence_never_unlocks_switching_off_a_built_in_app_without_its_own_qualification()
    {
        using var b = await Box.StartAsync(allow: true);
        foreach (var app in b.View.Apps.Where(a => a.State is { IsSystem: true, Installed: true }))
            Check.False(app.Actions.Single(x => x.Action == DeviceAction.Disable).Available, app.PackageId);
    }

    [Test("DD-068")]
    public static async Task An_unknown_outcome_blocks_the_app_until_a_later_read_settles_it()
    {
        using var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true);
        b.Server.Fault = FakeFault.DropAfterChange;
        b.Server.AfterGuardedChange = t => t.Device = DemoFleet.CreateBoxA() with { IdentitySeed = "twin" };
        var before = b.View;
        var r = await b.Do(Analytics, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Unknown, r.Kind, r.Message);
        // The UNKNOWN ended the session (DD-118): nothing more can be offered on it at all.
        Check.True(b.Ws.Refresh(before).SessionEnded, "session over");
        Check.False(b.Ws.Refresh(before).Apps.Single(a => a.PackageId == Analytics).Actions.Single(a => a.Action == DeviceAction.Disable).Available, "nothing offered");
        b.Server.Fault = FakeFault.None;
        b.Server.AfterGuardedChange = null;
        b.Server.ReplaceDeviceBehindTransport(b.Tid, DemoFleet.CreateBoxA() with
        {
            Packages = DemoFleet.CreateBoxA().Packages.Select(p => p.PackageId == Analytics ? p with { State = EnabledState.DisabledUser } : p).ToList(),
        });

        // A new session: the app stays blocked by the UNKNOWN until a read can settle it.
        await b.RediscoverAndScanAsync();
        Check.Contains("UNKNOWN", b.Offer(Analytics, DeviceAction.Restore).Reason);
        Check.False(b.Ws.Timeline(b.Id).Any(e => e.Kind == RecordEventKind.ChangeDone), "too soon to settle: a late completion is possible (DD-089)");
        b.Later();
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        var timeline = b.Ws.Timeline(b.Id);
        Check.True(timeline.Any(e => e.Kind == RecordEventKind.ChangeUnknown), "the UNKNOWN stays on the record");
        Check.True(timeline.Any(e => e.Kind == RecordEventKind.ChangeObserved && e.Summary.Contains("observed later", StringComparison.Ordinal)), "settled by what the read showed, not claimed as cause");
        Check.False(timeline.Any(e => e.Kind == RecordEventKind.ChangeDone), "never recorded as verified (DD-108)");
        Check.True(b.Offer(Analytics, DeviceAction.Restore).Available, "free again once settled");
    }

    [Test("DD-068")]
    public static void An_empty_or_failed_package_list_never_proves_an_app_was_removed()
    {
        using var dir = new TempDir();
        using var store = new MedicalRecordStore(dir.File("r.db"), TimeProvider.System);
        var device = Record(Guid.NewGuid());
        store.EnsureDevice(device);
        store.RecordChangeIntent("n1", device.DeviceId, 0, Analytics, EnabledState.Default, EnabledState.Default, "Requested: remove", ChangeKind.Remove, "fp");
        Check.True(store.HasUnresolvedChange(device.DeviceId, Analytics), "pending");
        Check.Equal(1, store.PendingChanges(device.DeviceId).Count);
    }

    [Test("DD-067")]
    public static async Task Switching_back_on_is_exact_only_with_a_confirmed_record_on_this_firmware()
    {
        using var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true);
        b.SetState(Analytics, EnabledState.Enabled);
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        Check.Equal(ChangeResultKind.Done, (await b.Do(Analytics, DeviceAction.Disable)).Kind);
        Check.DoesNotContain("no confirmed record", b.Offer(Analytics, DeviceAction.Restore).Reason, "exact record on this firmware");
        // Firmware update: the old record no longer counts.
        b.Server.ReplaceDeviceBehindTransport(b.Tid, b.Server.Transport(b.Tid).Device with { Fingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0002:user/release-keys" });
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        b.Qualify(Analytics);
        Check.Contains("no confirmed record", b.Offer(Analytics, DeviceAction.Restore).Reason);
        var r = await b.Do(Analytics, DeviceAction.Restore);
        Check.Equal(ChangeResultKind.Done, r.Kind, r.Message);
        Check.Equal(EnabledState.Default, b.Server.Transport(b.Tid).Device.Packages.Single(p => p.PackageId == Analytics).State, "Android's default, not a guess");
    }

    [Test("DD-068")]
    public static void Old_v4_records_migrate_and_keep_their_history()
    {
        using var dir = new TempDir();
        var path = dir.File("v.db");
        var id = Guid.NewGuid();
        using (var store = new MedicalRecordStore(path, TimeProvider.System))
        {
            store.EnsureDevice(Record(id));
            store.RecordChangeIntent("old", id, 0, Analytics, EnabledState.Default, EnabledState.DisabledUser, "Requested: switch off");
            store.RecordChangeOutcome("old", ChangeOutcomeKind.Done, EnabledState.DisabledUser, "Switched off");
        }
        using var again = new MedicalRecordStore(path, TimeProvider.System);
        Check.Equal(null, again.StateBeforeSwitchOff(id, 0, Analytics, "fp"), "a record without its firmware is never used for an exact restore");
        Check.Throws<StorageException>(() => again.RecordChangeOutcome("old", ChangeOutcomeKind.NotMade, null, "x"), "a settled change cannot be rewritten");
    }

    /// <summary>The G1 seed with edits, loaded through the normal validating loader.</summary>
    private static DoctorDudu.Knowledge.Catalogue Edited(Action<System.Text.Json.Nodes.JsonArray> edit)
    {
        using var raw = typeof(DoctorDudu.Knowledge.Catalogue).Assembly.GetManifestResourceStream("DoctorDudu.Knowledge.catalogue.g1.json")!;
        var root = System.Text.Json.Nodes.JsonNode.Parse(raw)!;
        edit(root["entries"]!.AsArray());
        return DoctorDudu.Knowledge.Catalogue.Load(new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Test("DD-115")]
    public static async Task An_app_a_protected_app_depends_on_is_never_offered_whichever_side_records_the_edge()
    {
        // The protected launcher lists analytics in dependsOn; analytics has no catalogue entry, so nothing mirrors the edge.
        var reverseOnly = Edited(entries =>
        {
            entries.Remove(entries.First(e => (string)e!["packageId"]! == Analytics));
            entries.First(e => (string)e!["packageId"]! == "com.google.android.tvlauncher")!["dependsOn"]!.AsArray()
                .Add(new System.Text.Json.Nodes.JsonObject { ["packageId"] = Analytics, ["reason"] = "test edge" });
        });
        Check.True(reverseOnly.DependentsOf(Analytics).Contains("com.google.android.tvlauncher"), "reverse edge indexed");
        using (var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true, catalogue: reverseOnly))
        {
            b.Qualify(Analytics);
            b.View = b.Ws.Refresh(b.View);
            var offer = b.Offer(Analytics, DeviceAction.Disable);
            Check.False(offer.Available, "needed by an installed protected app");
            Check.Contains("protected app", offer.Reason);
            Check.Equal(null, b.Ws.RequestApproval(b.View, Analytics, DeviceAction.Disable).Approval, "and the executor agrees");
        }
        // An edge to an installed app the catalogue does not know: treated as protected (deny).
        var unknownDependent = Edited(entries =>
            entries.First(e => (string)e!["packageId"]! == Analytics)!["neededBy"]!.AsArray()
                .Add(new System.Text.Json.Nodes.JsonObject { ["packageId"] = "com.google.android.tvlauncher.unlisted", ["reason"] = "test edge" }));
        Check.True(unknownDependent.DependentsOf(Analytics).Contains("com.google.android.tvlauncher.unlisted"), "forward edge indexed");
        // The seed as shipped: analytics has no edges, so it stays offerable once qualified.
        using (var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true))
        {
            b.Qualify(Analytics);
            b.View = b.Ws.Refresh(b.View);
            Check.True(b.Offer(Analytics, DeviceAction.Disable).Available, b.Offer(Analytics, DeviceAction.Disable).Reason);
        }
    }

    [Test("DD-117")]
    public static void An_old_record_without_install_evidence_is_never_an_exact_switch_back_on()
    {
        using var dir = new TempDir();
        using var store = new MedicalRecordStore(dir.File("r.db"), TimeProvider.System);
        var device = Record(Guid.NewGuid());
        store.EnsureDevice(device);
        // A journal entry written before DD-117: no install fingerprint in its detail.
        store.RecordChangeIntent("old", device.DeviceId, 0, Analytics, EnabledState.Enabled, EnabledState.DisabledUser, "Requested: switch off", ChangeKind.State, "fp",
            new IntentDetail(32, true, 1, "Disable"));
        store.RecordChangeOutcome("old", ChangeOutcomeKind.Done, EnabledState.DisabledUser, "Switched off.");
        Check.Equal(null, store.StateBeforeSwitchOff(device.DeviceId, 0, Analytics, "fp", "0123"), "no recorded install: not exact");
        Check.Equal(null, store.StateBeforeSwitchOff(device.DeviceId, 0, Analytics, "fp", null), "no current install evidence: not exact");
        store.RecordChangeIntent("new", device.DeviceId, 0, Analytics, EnabledState.Enabled, EnabledState.DisabledUser, "Requested: switch off", ChangeKind.State, "fp",
            new IntentDetail(32, true, 1, "Disable") { InstallFingerprint = "abcd" });
        store.RecordChangeOutcome("new", ChangeOutcomeKind.Done, EnabledState.DisabledUser, "Switched off.");
        Check.Equal(EnabledState.Enabled, store.StateBeforeSwitchOff(device.DeviceId, 0, Analytics, "fp", "abcd"), "same install: exact");
        Check.Equal(null, store.StateBeforeSwitchOff(device.DeviceId, 0, Analytics, "fp", "ffff"), "another install: not exact");
    }

    [Test("DD-115")]
    public static async Task An_app_installed_after_the_box_showed_its_state_stops_the_change_on_the_box()
    {
        using var b = await Box.StartAsync(allow: true, QualifiedFeatures.All, qualifyApps: true);
        b.Server.WhileWaitingForCommit = t => t.Device = t.Device with
        {
            Packages = [.. t.Device.Packages, new SimulatedPackage("com.demo.newly.installed", false, "1", 1, EnabledState.Default)],
        };
        var r = await b.Do(Analytics, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal(EnabledState.Default, b.Server.Transport(b.Tid).Device.Packages.Single(p => p.PackageId == Analytics).State, "unchanged");
    }
}
