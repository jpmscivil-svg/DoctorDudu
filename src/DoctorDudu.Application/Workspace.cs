using System.Security.Cryptography;
using DoctorDudu.Advisory;
using DoctorDudu.Android.Read;
using DoctorDudu.Domain;
using DoctorDudu.Evidence.Fetch;
using DoctorDudu.Knowledge;
using DoctorDudu.Storage;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Application;

/// <summary>A device the app can read from: simulated (demo) or live (G2 reads, G3 guarded changes).</summary>
/// <summary>A confirmed bulk look-up: exactly these app ids, to these hosts, once, before it expires (DD-096).</summary>
public sealed record ResearchPlan(string Token, Guid DeviceId, IReadOnlyList<string> Targets, IReadOnlyList<string> Hosts, DateTimeOffset ExpiresAt);

/// <summary>One scan's cost and whether it was complete: a full package list from an uninterrupted session (DD-111).</summary>
public sealed record ScanStats(string Alias, TimeSpan Elapsed, int Reads, long StdoutChars)
{
    public bool Complete { get; init; }
}

/// <summary>
/// One hardware qualification (DD-106): exactly one kind of change, for one app at one version, on one box and firmware,
/// with the lab evidence that passed. Records are exact: no wildcard app, no blanket feature, and one record never
/// lends its app or feature to another. In this version only enabled-state changes can be qualified at all.
/// </summary>
public sealed record Qualification(Guid DeviceId, string Build, QualifiedFeatures Feature, string PackageId, long VersionCode, string EvidenceId);

/// <summary>
/// The owner's explicit authorisation of ONE physical test step (DD-119): one box, firmware, app, version and install,
/// the state it must be in now, the one action and the state it leads to, until an expiry, under one evidence id.
/// It is not a qualification: it allows exactly one attempt, is spent when that attempt starts, and the inverse needs
/// its own authorisation. Nothing in the shipped app creates one (only the separate first-test harness does).
/// </summary>
public sealed record OneTestAuthorisation(Guid DeviceId, string Build, string PackageId, long VersionCode, string InstallFingerprint,
    EnabledState Before, DeviceAction Action, EnabledState Target, DateTimeOffset Expires, string EvidenceId);

/// <summary>Which boxes may be changed, and which exact changes passed qualification where (DD-065/083/106).</summary>
public sealed class ChangePermissions
{
    private readonly HashSet<Guid> _allowed = [];
    private readonly List<Qualification> _qualified = [];
    private readonly Lock _gate = new();
    private long _revision;

    /// <summary>Raised when the owner allows or stops changes on a box (the desktop app saves the list).</summary>
    public Action<IReadOnlyList<Guid>>? Changed { get; set; }

    /// <summary>Goes up whenever anything here changes; a pending confirmation is bound to it (DD-105).</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public bool Allows(Guid deviceId) { lock (_gate) return _allowed.Contains(deviceId); }

    public void Load(IEnumerable<Guid> ids) { lock (_gate) { _allowed.Clear(); _allowed.UnionWith(ids); } Interlocked.Increment(ref _revision); }

    public void Set(Guid deviceId, bool allowed)
    {
        Guid[] now;
        lock (_gate)
        {
            if (allowed) _allowed.Add(deviceId); else _allowed.Remove(deviceId);
            now = [.. _allowed];
        }
        Interlocked.Increment(ref _revision);
        Changed?.Invoke(now);
    }

    /// <summary>The only feature that can be qualified in this version (GPT review 23: one reversible change first).</summary>
    public const QualifiedFeatures Qualifiable = QualifiedFeatures.SwitchOffOn;

    /// <summary>Records a passed qualification (from a reviewed G4c run). Nothing in the app adds these by itself.</summary>
    public void Qualify(Qualification q)
    {
        ArgumentNullException.ThrowIfNull(q);
        if (q.Feature != Qualifiable) throw new ArgumentException("Only switching an app off and on can be qualified in this version, one feature per record.", nameof(q));
        PackageId.Require(q.PackageId);
        if (string.IsNullOrWhiteSpace(q.Build) || string.IsNullOrWhiteSpace(q.EvidenceId) || q.VersionCode < 0 || q.DeviceId == Guid.Empty)
            throw new ArgumentException("A qualification names the box, firmware, app version and the lab evidence.", nameof(q));
        lock (_gate) _qualified.Add(q);
        Interlocked.Increment(ref _revision);
    }

    /// <summary>
    /// What is qualified for exactly this app and version on this box and firmware. A new firmware or app version starts
    /// with nothing; an unknown version matches nothing.
    /// </summary>
    public QualifiedFeatures For(Guid deviceId, string? build, string packageId, long? versionCode)
    {
        if (build is null || versionCode is null) return QualifiedFeatures.None;
        lock (_gate)
            return _qualified.Where(q => q.DeviceId == deviceId && q.Build == build && q.PackageId == packageId && q.VersionCode == versionCode)
                .Aggregate(QualifiedFeatures.None, (f, q) => f | q.Feature);
    }

    private readonly List<OneTestAuthorisation> _oneTests = [];
    private readonly HashSet<OneTestAuthorisation> _spent = [];

    /// <summary>Records the owner's authorisation of one test step (DD-119). Only switch off / switch back on, one step each.</summary>
    public void AuthoriseOneTest(OneTestAuthorisation a)
    {
        ArgumentNullException.ThrowIfNull(a);
        PackageId.Require(a.PackageId);
        var targetOk = a.Action switch
        {
            DeviceAction.Disable => a.Target == EnabledState.DisabledUser && a.Before is EnabledState.Default or EnabledState.Enabled,
            DeviceAction.Restore => a.Target is EnabledState.Default or EnabledState.Enabled && a.Before == EnabledState.DisabledUser,
            _ => false,
        };
        if (!targetOk) throw new ArgumentException("A test step is one switch-off (from on) or one switch-back-on (from switched off).", nameof(a));
        if (a.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(a.Build) || string.IsNullOrWhiteSpace(a.EvidenceId) || a.VersionCode < 0
            || a.InstallFingerprint is not { Length: 32 } || !a.InstallFingerprint.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A test step names the box, firmware, app version, install and the evidence id.", nameof(a));
        lock (_gate) _oneTests.Add(a);
        Interlocked.Increment(ref _revision);
    }

    /// <summary>The unspent, unexpired authorisation that matches this app exactly as it is now, if any.</summary>
    public OneTestAuthorisation? OneTestFor(Guid deviceId, string? build, PackageObservation? state, DateTimeOffset now)
    {
        if (build is null || state is not { Installed: true, VersionCode: { } v, Install: { } install }) return null;
        var fp = install.Fingerprint();
        lock (_gate)
            return _oneTests.FirstOrDefault(a => !_spent.Contains(a) && now < a.Expires && a.DeviceId == deviceId && a.Build == build
                && a.PackageId == state.PackageId && a.VersionCode == v && a.InstallFingerprint == fp && a.Before == state.EnabledState);
    }

    /// <summary>Spends the authorisation: true for the one attempt that takes it. (The policy revision is unchanged, so the
    /// confirmed plan that spent it stays valid until its COMMIT.)</summary>
    public bool TrySpendOneTest(OneTestAuthorisation a)
    {
        lock (_gate) return _oneTests.Contains(a) && _spent.Add(a);
    }

    /// <summary>Box-wide maintenance (cache trimming) cannot be qualified in this version.</summary>
    public static bool BoxWideQualified(QualifiedFeatures feature) => false;
}

public interface IDeviceSource
{
    Guid DeviceId { get; }
    string Alias { get; }
    bool IsSimulated { get; }
    ConnectionKind Connection { get; }
    IReadExecutor Reader { get; }
    /// <summary>Keyed identity fingerprint (HMAC). Never a raw identifier.</summary>
    ReadOnlyMemory<byte> IdentityFingerprint { get; }
    /// <summary>The boot of the box this session reads from: null before the first read, "" if the box hides it.</summary>
    string? BootId => null;
    /// <summary>False once a read came from a different box or a different boot: nothing more is used from this session (DD-109).</summary>
    bool SessionValid => true;
}

public sealed record AppItem(
    string PackageId,
    string DisplayName,
    ObservationStatus Status,
    string? StatusProblem,
    PackageObservation? State,
    CatalogueEntry? Entry,
    Recommendation Recommendation,
    OwnerDecision Decision,
    IReadOnlyList<ActionAvailability> Actions,
    string DeviceModel,
    string DeviceBuild,
    ResearchSummary? Research = null)
{
    /// <summary>True when the app is kept out of the background (RUN_ANY_IN_BACKGROUND = ignore); null if unreadable.</summary>
    public bool? BackgroundBlocked { get; init; }
    /// <summary>Switching back on would restore a recorded state from this firmware (otherwise it is Android's default).</summary>
    public bool ExactRestoreKnown { get; init; }
}

public sealed record DeviceView(
    DeviceRecord Device,
    DeviceSnapshot Snapshot,
    IReadOnlyList<AppItem> Apps,
    string IdentityExplanation)
{
    /// <summary>Set when a scan in this session found different firmware from the previous scan.</summary>
    public FirmwareChange? FirmwareChanged { get; init; }
    /// <summary>A read came from a different box or after a restart: this session is over and nothing more is changed (DD-109).</summary>
    public bool SessionEnded { get; init; }
    /// <summary>Whether the box lets Doctor Dudu notice a restart (its boot id). Without it the box stays read-only.</summary>
    public BootCheck BootCheck { get; init; }
}

/// <summary>Whether a box shows its boot id to the shell (DD-109; never the id itself).</summary>
public enum BootCheck { NotApplicable, NotYetRead, Available, Unavailable }

/// <summary>
/// The box's firmware changed since the last scan (e.g. a system update). <see cref="Undone"/> lists apps whose
/// switch-off or removal, confirmed earlier by Doctor Dudu, is no longer in place.
/// </summary>
public sealed record FirmwareChange(string FromFingerprint, string ToFingerprint, IReadOnlyList<string> Undone)
{
    /// <summary>The release/build part of a fingerprint (e.g. "9/PI/3933"), for display.</summary>
    public static string BuildPart(string fingerprint) => fingerprint.Split(':') is { Length: >= 3 } p ? p[1] : fingerprint;
}

/// <summary>Application workflows: scan (read-only), recommend, record owner decisions, show history.</summary>
public sealed partial class Workspace : IDisposable
{
    public const int UserId = 0;

    private IReadOnlyList<IDeviceSource> _sources;
    private readonly MedicalRecordStore _store;
    private readonly Catalogue _catalogue;
    private readonly Recommender _recommender;
    private readonly IAdvisor _advisor;
    private readonly IEvidenceFetcher _fetcher;
    private readonly TimeProvider _clock;

    public UrlGate FetchGate { get; }
    public FetchSettings FetchSettings { get; } = FetchSettings.Default;
    public Catalogue Catalogue => _catalogue;

    private readonly IChangeSender? _changes;
    private readonly IAddressNamer? _namer;
    private readonly Dictionary<Guid, FirmwareChange> _firmwareChanges = [];

    public Workspace(IReadOnlyList<IDeviceSource> sources, string databasePath, TimeProvider clock, Catalogue? catalogue = null, IChangeSender? changes = null,
        Func<UrlGate, FetchSettings, IEvidenceFetcher>? fetcher = null, IAddressNamer? namer = null)
    {
        _changes = changes;
        _namer = namer;
        _sources = sources;
        _clock = clock;
        _store = new MedicalRecordStore(databasePath, clock);
        _catalogue = catalogue ?? Catalogue.LoadEmbeddedSeed();
        _recommender = new Recommender(_catalogue);
        _advisor = new CatalogueExplainer(_catalogue);
        FetchGate = UrlGate.LoadEmbedded();
        _fetcher = fetcher?.Invoke(FetchGate, FetchSettings) ?? new DisabledEvidenceFetcher(FetchGate);
    }

    public IReadOnlyList<IDeviceSource> Sources => _sources;

    /// <summary>Replaces the device list after a fresh discovery (live mode). History stays keyed by device id.</summary>
    public void SetSources(IReadOnlyList<IDeviceSource> sources) => _sources = sources ?? throw new ArgumentNullException(nameof(sources));

    public DurabilityCheck StorageDurability => _store.Durability;

    /// <summary>Identity tiers across all enrolled devices; duplicates are quarantined to tier C.</summary>
    public IdentityTier TierFor(IDeviceSource source, bool serialIsPlaceholder)
    {
        if (source.IdentityFingerprint.IsEmpty) return IdentityTier.C;
        var duplicates = _sources.Count(s => s.IdentityFingerprint.Length == source.IdentityFingerprint.Length &&
            CryptographicOperations.FixedTimeEquals(s.IdentityFingerprint.Span, source.IdentityFingerprint.Span));
        if (duplicates > 1) return IdentityTier.C;
        return serialIsPlaceholder ? IdentityTier.B : IdentityTier.A;
    }

    public async Task<DeviceView> ScanAsync(Guid deviceId, CancellationToken ct)
    {
        // A scan never overlaps a change on the same box, so settling and changing cannot race (DD-089).
        var gate = _deviceLocks.GetOrAdd(deviceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ScanCoreAsync(deviceId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<DeviceView> ScanCoreAsync(Guid deviceId, CancellationToken ct)
    {
        var source = _sources.FirstOrDefault(s => s.DeviceId == deviceId) ?? throw new InvalidOperationException("That box is no longer listed. Use Find boxes.");
        var counter = new CountingReader(source.Reader);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var inspector = new DeviceInspector(counter, _clock);
        // Demo boxes answer instantly, so they read everything; real boxes read per-app memory when it is asked for.
        var snap = await inspector.SnapshotAsync(UserId, ct, includeProcesses: source.IsSimulated).ConfigureAwait(false);
        var complete = snap.InventoryComplete && source.SessionValid && snap.Fingerprint.Value is not null;
        ScanCompleted?.Invoke(new ScanStats(source.Alias, System.Diagnostics.Stopwatch.GetElapsedTime(started), counter.Reads, counter.Bytes) { Complete = complete });

        var firmware = new FirmwareEpoch(snap.Fingerprint.Value ?? "unknown", snap.AndroidRelease.Value ?? "?",
            int.TryParse(snap.SdkLevel.Value, out var sdk) ? sdk : 0);
        var tier = TierFor(source, snap.SerialIsPlaceholder);
        var record = new DeviceRecord(source.DeviceId, source.Alias, snap.Manufacturer.Value ?? "Unknown",
            snap.Model.Value ?? "Unknown", snap.SerialIsPlaceholder, tier, firmware, source.Connection, source.IsSimulated);

        _store.EnsureDevice(record);
        ResolvePending(record.DeviceId, snap, source.SessionValid);
        // A new scan replaces what any pending confirmation was based on (DD-105).
        BumpRevision();
        var unresolved = snap.Packages.Count(p => p.Status != ObservationStatus.Observed);
        var changedFrom = _store.RecordSnapshot(deviceId, firmware, snap.Packages.Count, unresolved);
        if (changedFrom is not null)
        {
            var now = snap.Packages.Where(p => p.State is not null).ToDictionary(p => p.PackageId, p => p.State!, StringComparer.Ordinal);
            var undone = _store.LastConfirmedChanges(deviceId, UserId)
                .Where(c => now.TryGetValue(c.Key, out var st) && (c.Value.Kind == ChangeKind.Remove ? st.Installed
                    : c.Value.Kind == ChangeKind.State && c.Value.To == EnabledState.DisabledUser && st.Installed && st.EnabledState != EnabledState.DisabledUser))
                .Select(c => c.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            _firmwareChanges[deviceId] = new FirmwareChange(changedFrom, firmware.BuildFingerprint, undone);
        }

        return Build(record, snap);
    }

    /// <summary>Measured after every scan (G4b): wall time, number of reads and bytes received. The desktop app logs it.</summary>
    public Action<ScanStats>? ScanCompleted { get; set; }

    private sealed class CountingReader(IReadExecutor inner) : IReadExecutor
    {
        public int Reads;
        public long Bytes;

        public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
        {
            var o = await inner.ExecuteAsync(command, ct).ConfigureAwait(false);
            Interlocked.Increment(ref Reads);
            Interlocked.Add(ref Bytes, o.Stdout.Length);
            return o;
        }
    }

    /// <summary>Re-applies current decisions to an existing snapshot without rescanning or logging a scan.</summary>
    public DeviceView Refresh(DeviceView view) => Build(view.Device, view.Snapshot);

    private DeviceView Build(DeviceRecord record, DeviceSnapshot snap)
    {
        var decisions = _store.GetDecisions(record.DeviceId, UserId);
        var research = _store.LoadResearch(record.DeviceId, UserId);
        var installed = snap.Packages.Where(p => p.State is { Installed: true }).Select(p => p.PackageId).ToHashSet(StringComparer.Ordinal);
        var apps = snap.Packages.Select(row =>
        {
            var entry = _catalogue.Find(row.PackageId);
            var rec = _recommender.Recommend(row.PackageId, row.State, record.Model, record.Firmware.BuildFingerprint, installed);
            ResearchSummary? summary = null;
            // Research done for another firmware is stale: it never moves a suggestion (DD-097).
            if (research.TryGetValue(row.PackageId, out var payload) && ResearchAdvisor.Deserialize(payload) is { } report
                && (report.Build is null || report.Build == record.Firmware.BuildFingerprint))
            {
                summary = ResearchAdvisor.Conclude(report, entry, row.State);
                // Research settles an "Investigate" only; it never weakens Keep or the protected list.
                if (rec.Suggestion == SuggestedDecision.Investigate && summary.Suggestion is { } decided)
                {
                    rec = new Recommendation(row.PackageId, decided, summary.Headline + " (from research)", summary.Reasons, summary.Scope);
                    entry ??= ResearchAdvisor.ProvisionalEntry(row.PackageId, summary, record.Model);
                }
            }
            var decision = decisions.TryGetValue(row.PackageId, out var d) ? d.Decision : OwnerDecision.None;
            bool? bg = snap.BackgroundBlocked?.Value is { } blockedSet ? blockedSet.Contains(row.PackageId) : null;
            // The buttons use exactly the executor's policy: catalogue evidence only, never the research guess (DD-076).
            var context = ContextFor(record, row.PackageId, row.State, record.Firmware.BuildFingerprint, installed, decision);
            var actions = Enum.GetValues<DeviceAction>().Select(a => ActionGate.For(a, _catalogue.Find(row.PackageId), row.State, TargetFor(record), bg, context)).ToList();
            return new AppItem(row.PackageId, entry?.Label ?? row.PackageId, row.Status, row.Problem, row.State, entry, rec, decision, actions,
                record.Model, record.Firmware.BuildFingerprint, summary) { BackgroundBlocked = bg, ExactRestoreKnown = context.ExactRestoreKnown };
        }).ToList();

        var identity = record.Tier switch
        {
            IdentityTier.A => "Unique fingerprint and a reliable serial number.",
            IdentityTier.B => "Unique fingerprint, but the serial number is a placeholder shared with other boxes. Doctor Dudu tells your boxes apart by the fingerprint.",
            _ => "Identity is weak or duplicated. Doctor Dudu will read this box but never change it.",
        };
        var src = _sources.FirstOrDefault(x => x.DeviceId == record.DeviceId);
        return new DeviceView(record, snap, apps, identity)
        {
            FirmwareChanged = _firmwareChanges.GetValueOrDefault(record.DeviceId),
            SessionEnded = src is not null && !src.SessionValid,
            BootCheck = src is null || src.IsSimulated ? BootCheck.NotApplicable : src.BootId switch { null => BootCheck.NotYetRead, "" => BootCheck.Unavailable, _ => BootCheck.Available },
        };
    }

    /// <summary>Boxes the owner has allowed changes on. Every other live box is read-only (DD-065).</summary>
    public ChangePermissions Permissions { get; } = new();

    /// <summary>The non-app inputs to the change policy, read fresh each time (DD-065/067/068).</summary>
    private ChangeContext ContextFor(DeviceRecord record, string packageId, PackageObservation? state, string? build,
        IReadOnlySet<string> installed, OwnerDecision? decision = null, IReadOnlySet<string>? roles = null, bool rolesChecked = false)
    {
        var entry = _catalogue.Find(packageId);
        var features = Permissions.For(record.DeviceId, build, packageId, state?.VersionCode);
        return new ChangeContext
        {
            InProtectedRole = roles?.Contains(packageId) == true,
            RolesKnown = rolesChecked || roles is not null ? roles is not null : null,
            Decision = decision ?? (_store.GetDecisions(record.DeviceId, UserId).TryGetValue(packageId, out var d) ? d.Decision : OwnerDecision.None),
            DeviceAllowsChanges = Permissions.Allows(record.DeviceId),
            HasUnresolvedChange = _store.HasUnresolvedChange(record.DeviceId, packageId),
            // Both edge directions (DD-115): an installed app that is protected or critical, or unknown to the catalogue, and needs this one.
            NeededByProtectedApp = _catalogue.DependentsOf(packageId).Any(n => installed.Contains(n) && (_catalogue.Find(n) is not { } dep || dep.Protected || dep.Risk == RiskTier.Critical)),
            Evidence = entry is null || entry.Evidence.Count == 0 ? EvidenceScope.Unknown : entry.Evidence.Select(e => e.ScopeFor(record.Model, build)).Min(),
            ExactRestoreKnown = state is not null && _store.StateBeforeSwitchOff(record.DeviceId, UserId, packageId, build, state.Install?.Fingerprint()) is not null,
            Qualified = features,
            OneTestAuthorised = features.HasFlag(QualifiedFeatures.SwitchOffOn) ? null : Permissions.OneTestFor(record.DeviceId, build, state, _clock.GetUtcNow())?.Action,
        };
    }

    private ChangeContext ContextFor(DeviceView view, string packageId, PackageObservation? state, string? build) =>
        ContextFor(view.Device, packageId, state, build,
            view.Snapshot.Packages.Where(p => p.State is { Installed: true }).Select(p => p.PackageId).ToHashSet(StringComparer.Ordinal));

    /// <summary>The target from the live source now, not from a possibly stale view (DD-085).</summary>
    private ChangeTarget TargetFor(IDeviceSource source, DeviceRecord record) =>
        source.IsSimulated || _changes is null ? ChangeTarget.Demo
        : source.IdentityFingerprint.IsEmpty || record.Tier == IdentityTier.C || !source.SessionValid ? ChangeTarget.LiveWithoutIdentity
        : ChangeTarget.Live;

    private ChangeTarget TargetFor(DeviceRecord record) =>
        record.IsSimulated || _changes is null ? ChangeTarget.Demo
        : record.Tier == IdentityTier.C || _sources.FirstOrDefault(s => s.DeviceId == record.DeviceId) is { SessionValid: false } ? ChangeTarget.LiveWithoutIdentity
        : ChangeTarget.Live;

    public void SetDecision(Guid deviceId, string packageId, OwnerDecision decision)
    {
        _store.SetDecision(deviceId, UserId, packageId, decision);
        BumpRevision();
    }

    private long _revision;
    private void BumpRevision() => Interlocked.Increment(ref _revision);

    /// <summary>
    /// Everything a pending confirmation depends on besides the box: owner decisions, scans, allowed boxes and
    /// qualifications. Any change cancels confirmations issued before it (DD-105).
    /// </summary>
    public long PolicyRevision => Interlocked.Read(ref _revision) + Permissions.Revision;

    public IReadOnlyList<RecordEvent> Timeline(Guid deviceId) => _store.Timeline(deviceId);

    public Task<Explanation> ExplainAsync(AppItem item, CancellationToken ct) => _advisor.ExplainAsync(item.PackageId, item.Recommendation, ct);

    public Task<FetchResult> PreviewFetchAsync(string url, CancellationToken ct) => _fetcher.FetchAsync(url, ct);

    /// <summary>"Look it up": short exact quotes from the reviewed sources. Only the app id leaves the PC.</summary>
    public Task<ResearchReport> ResearchAsync(AppItem item, CancellationToken ct) =>
        WebResearch.RunAsync(_fetcher, item.PackageId, item.DeviceModel, _clock, ct);

    /// <summary>
    /// "Investigate all": looks up every app whose suggestion is still Investigate, keeps each result, and returns the
    /// rebuilt view. Shared source files are fetched once per run. Nothing is changed on the box.
    /// </summary>
    /// <summary>
    /// The exact list a bulk look-up will send, minted for the owner's confirmation (DD-096). The executor uses this list
    /// and nothing else; the plan can be used once, within two minutes.
    /// </summary>
    public ResearchPlan PlanResearch(DeviceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var targets = view.Apps.Where(a => a.Recommendation.Suggestion == SuggestedDecision.Investigate && a.Status == ObservationStatus.Observed
                && a.Decision == OwnerDecision.None && a.State?.EnabledState != EnabledState.DisabledUser)
            .Select(a => a.PackageId).ToList();
        var hosts = targets.Count == 0 ? [] : WebResearch.PlannedUrls(targets[0], view.Device.Model).Select(u => new Uri(u).Host).Distinct().ToList();
        var plan = new ResearchPlan(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), view.Device.DeviceId, targets, hosts, _clock.GetUtcNow() + ApprovalLifetime);
        _researchPlans[plan.Token] = plan;
        return plan;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ResearchPlan> _researchPlans = new(StringComparer.Ordinal);

    public async Task<DeviceView> ResearchAllAsync(DeviceView view, ResearchPlan plan, IProgress<(int Done, int Total, string PackageId)>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(plan);
        // The confirmed plan, once, unaltered, in time, for this box, with research switched on.
        if (!_researchPlans.TryRemove(plan.Token, out var issued) || issued != plan || _clock.GetUtcNow() > plan.ExpiresAt
            || plan.DeviceId != view.Device.DeviceId || !FetchSettings.Enabled)
            return view;
        var targets = plan.Targets;
        var cache = new Dictionary<string, FetchResult>(StringComparer.Ordinal);
        for (var i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((i, targets.Count, targets[i]));
            var report = await WebResearch.RunAsync(_fetcher, targets[i], view.Device.Model, _clock, ct, cache).ConfigureAwait(false);
            report = report with { Build = view.Device.Firmware.BuildFingerprint };
            _store.SaveResearch(view.Device.DeviceId, UserId, targets[i], report.At, ResearchAdvisor.Serialize(report));
        }
        progress?.Report((targets.Count, targets.Count, ""));
        return Build(view.Device, view.Snapshot);
    }

    /// <summary>Looks one app up and keeps the result, so its recommendation can update.</summary>
    public async Task<DeviceView> ResearchOneAsync(DeviceView view, string packageId, CancellationToken ct)
    {
        var report = await WebResearch.RunAsync(_fetcher, packageId, view.Device.Model, _clock, ct).ConfigureAwait(false) with { Build = view.Device.Firmware.BuildFingerprint };
        if (FetchSettings.Enabled) _store.SaveResearch(view.Device.DeviceId, UserId, packageId, report.At, ResearchAdvisor.Serialize(report));
        return Build(view.Device, view.Snapshot);
    }

    public void Dispose() => _store.Dispose();

    /// <summary>How long after an attempt a later read may settle it: a package manager call that timed out can still complete late (DD-089).</summary>
    public static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Records what a later scan shows about unfinished or UNKNOWN changes, only when that read can speak for them:
    /// a complete scan of a session that was not interrupted, the same firmware as the attempt, at least
    /// <see cref="SettleAfter"/> later, a clean read of the app with its version, and the same version and install as
    /// the approval. What is recorded is an observation (target, before, or conflict), never a verified change, so it
    /// never becomes the record an exact switch-back-on relies on (DD-089, DD-108). A conflict stays unresolved.
    /// </summary>
    private void ResolvePending(Guid deviceId, DeviceSnapshot snap, bool sessionValid)
    {
        if (!sessionValid || !snap.InventoryComplete) return;
        var now = _clock.GetUtcNow();
        foreach (var p in _store.PendingChanges(deviceId))
        {
            if (now - p.RequestedAt < SettleAfter) continue;
            if (p.Build is null || p.Build != snap.Fingerprint.Value) continue;
            var row = snap.Packages.FirstOrDefault(r => r.PackageId == p.PackageId);
            const string Note = " (observed later; not proof that Doctor Dudu's command caused it)";
            if (p.Kind == ChangeKind.Background)
            {
                // Held back in this version: background changes are not reconciled from a yes/no view of the mode (DD-108).
                continue;
            }
            if (p.Kind != ChangeKind.State)
            {
                var installed = row?.State?.Installed;
                if (row is not null && row.Status != ObservationStatus.Observed) continue;
                var reached = p.Kind == ChangeKind.Remove ? row is null || installed == false : installed == true;
                var before = p.Kind == ChangeKind.Remove ? installed == true : installed == false;
                if (reached) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.ObservedTarget, row?.State?.EnabledState, $"{p.PackageId} is {(p.Kind == ChangeKind.Remove ? "removed" : "back")}{Note}.");
                else if (before) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.ObservedBefore, row?.State?.EnabledState, $"{p.PackageId} is as it was before{Note}.");
                continue;
            }
            // A state change is settled only by the same install of the app: present, installed, version known and unchanged.
            if (row is not { Status: ObservationStatus.Observed, State: { Installed: true, VersionCode: { } version } st }) continue;
            if (p.Detail?.VersionCode is not { } approvedVersion || approvedVersion != version) continue;
            // The same install too (DD-117): a reinstall at the same version is another app as far as this change goes.
            if (p.Detail.InstallFingerprint is not { } approvedInstall || st.Install?.Fingerprint() != approvedInstall) continue;
            var state = st.EnabledState;
            if (state == p.To) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.ObservedTarget, state, $"{p.PackageId} is {EnabledStateText.Describe(state).ToLowerInvariant()}{Note}.");
            else if (state == p.From) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.ObservedBefore, state, $"{p.PackageId} is as it was before{Note}.");
            else _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.Conflict, state,
                $"{p.PackageId} is {EnabledStateText.Describe(state).ToLowerInvariant()}, which is neither the state before nor the one requested. Left unresolved: check it on the box.");
        }
    }
}
