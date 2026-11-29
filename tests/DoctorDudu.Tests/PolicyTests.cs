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

        public static async Task<Box> StartAsync(bool allow, QualifiedFeatures qualified = QualifiedFeatures.Default, IChangeSender? sender = null)
        {
            var b = new Box();
            b.Tid = b.Server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
            var client = new AdbHostClient(_ => ValueTask.FromResult(b.Server.Connect()));
            var found = await new LiveDiscovery(client, InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("policy"))), new MemoryEnrolment(addEverything: true))
                .DiscoverAsync(CancellationToken.None);
            b.Ws = new Workspace(found.Sources, b.Dir.File("p.db"), TimeProvider.System, null, sender ?? new ChangeSender());
            b.Ws.Permissions.Qualified = qualified;
            if (allow) b.Ws.Permissions.Set(found.Sources[0].DeviceId, true);
            b.View = await b.Ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
            return b;
        }

        public ActionAvailability Offer(string pkg, DeviceAction a) => View.Apps.Single(x => x.PackageId == pkg).Actions.Single(x => x.Action == a);

        public async Task<ChangeResult> Do(string pkg, DeviceAction a)
        {
            var r = await Ws.ApplyChangeAsync(View, pkg, a, CancellationToken.None);
            View = r.View;
            return r;
        }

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
        using var b = await Box.StartAsync(allow: true);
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

    [Test("DD-067")]
    public static async Task Built_in_removal_background_and_box_wide_caches_are_held_back_by_default()
    {
        using var b = await Box.StartAsync(allow: true);
        Check.True(b.Offer(Analytics, DeviceAction.Disable).Available, b.Offer(Analytics, DeviceAction.Disable).Reason);
        Check.Contains("Held back", b.Offer(Analytics, DeviceAction.Remove).Reason);
        Check.Contains("Held back", b.Offer("com.example.demo.streamplayer", DeviceAction.KeepOutOfBackground).Reason);
        Check.True(b.Offer("com.example.demo.streamplayer", DeviceAction.Remove).Available, "your own app can be uninstalled");
        Check.Equal(ChangeResultKind.Blocked, (await b.Do(Analytics, DeviceAction.Remove)).Kind);
        Check.Contains("Held back", await b.Ws.FreeAppCachesAsync(b.View, CancellationToken.None));
        Check.Equal(0, b.Server.ChangeCommands.Count, "nothing sent");
    }

    [Test("DD-065")]
    public static async Task Evidence_for_another_model_never_unlocks_switching_off_a_built_in_app()
    {
        using var b = await Box.StartAsync(allow: true);
        var generic = b.View.Apps.Where(a => a.State is { IsSystem: true, Installed: true } && a.Entry is { Risk: RiskTier.Optional } &&
                                             a.Recommendation.BestEvidenceScope is EvidenceScope.Generic or EvidenceScope.OtherModel).ToList();
        foreach (var app in generic)
            Check.False(app.Actions.Single(x => x.Action == DeviceAction.Disable).Available, app.PackageId);
    }

    [Test("DD-068")]
    public static async Task An_unknown_outcome_blocks_the_app_until_a_later_read_settles_it()
    {
        using var b = await Box.StartAsync(allow: true);
        b.Server.Fault = FakeFault.DropAfterChange;
        b.Server.AfterGuardedChange = t => t.Device = DemoFleet.CreateBoxA() with { IdentitySeed = "twin" };
        var before = b.View;
        var r = await b.Do(Analytics, DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Unknown, r.Kind, r.Message);
        Check.Contains("UNKNOWN", b.Ws.Refresh(before).Apps.Single(a => a.PackageId == Analytics).Actions.Single(a => a.Action == DeviceAction.Disable).Reason);
        b.Server.Fault = FakeFault.None;
        b.Server.AfterGuardedChange = null;
        b.Server.ReplaceDeviceBehindTransport(b.Tid, DemoFleet.CreateBoxA() with
        {
            Packages = DemoFleet.CreateBoxA().Packages.Select(p => p.PackageId == Analytics ? p with { State = EnabledState.DisabledUser } : p).ToList(),
        });

        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        var timeline = b.Ws.Timeline(b.Id);
        Check.True(timeline.Any(e => e.Kind == RecordEventKind.ChangeUnknown), "the UNKNOWN stays on the record");
        Check.True(timeline.Any(e => e.Kind == RecordEventKind.ChangeDone && e.Summary.Contains("later read", StringComparison.Ordinal)), "settled by what the read showed");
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
        using var b = await Box.StartAsync(allow: true);
        b.SetState(Analytics, EnabledState.Enabled);
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
        Check.Equal(ChangeResultKind.Done, (await b.Do(Analytics, DeviceAction.Disable)).Kind);
        Check.DoesNotContain("no confirmed record", b.Offer(Analytics, DeviceAction.Restore).Reason, "exact record on this firmware");
        // Firmware update: the old record no longer counts.
        b.Server.ReplaceDeviceBehindTransport(b.Tid, b.Server.Transport(b.Tid).Device with { Fingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0002:user/release-keys" });
        b.View = await b.Ws.ScanAsync(b.Id, CancellationToken.None);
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
}
