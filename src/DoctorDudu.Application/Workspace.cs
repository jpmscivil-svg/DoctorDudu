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
public sealed record ScanStats(string Alias, TimeSpan Elapsed, int Reads, long StdoutChars);

/// <summary>Which boxes may be changed, and which kinds of change this build has qualified (DD-065, G4a).</summary>
public sealed class ChangePermissions
{
    private readonly HashSet<Guid> _allowed = [];
    private readonly Lock _gate = new();

    /// <summary>Kinds of change this build offers on an allowed box.</summary>
    public QualifiedFeatures Qualified { get; set; } = QualifiedFeatures.Default;

    /// <summary>Raised when the owner allows or stops changes on a box (the desktop app saves the list).</summary>
    public Action<IReadOnlyList<Guid>>? Changed { get; set; }

    public bool Allows(Guid deviceId) { lock (_gate) return _allowed.Contains(deviceId); }

    public void Load(IEnumerable<Guid> ids) { lock (_gate) { _allowed.Clear(); _allowed.UnionWith(ids); } }

    public void Set(Guid deviceId, bool allowed)
    {
        Guid[] now;
        lock (_gate)
        {
            if (allowed) _allowed.Add(deviceId); else _allowed.Remove(deviceId);
            now = [.. _allowed];
        }
        Changed?.Invoke(now);
    }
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
}

public sealed record DeviceView(
    DeviceRecord Device,
    DeviceSnapshot Snapshot,
    IReadOnlyList<AppItem> Apps,
    string IdentityExplanation)
{
    /// <summary>Set when a scan in this session found different firmware from the previous scan.</summary>
    public FirmwareChange? FirmwareChanged { get; init; }
}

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
        var source = _sources.FirstOrDefault(s => s.DeviceId == deviceId) ?? throw new InvalidOperationException("That box is no longer listed. Use Find boxes.");
        var counter = new CountingReader(source.Reader);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var inspector = new DeviceInspector(counter, _clock);
        // Demo boxes answer instantly, so they read everything; real boxes read per-app memory when it is asked for.
        var snap = await inspector.SnapshotAsync(UserId, ct, includeProcesses: source.IsSimulated).ConfigureAwait(false);
        ScanCompleted?.Invoke(new ScanStats(source.Alias, System.Diagnostics.Stopwatch.GetElapsedTime(started), counter.Reads, counter.Bytes));

        var firmware = new FirmwareEpoch(snap.Fingerprint.Value ?? "unknown", snap.AndroidRelease.Value ?? "?",
            int.TryParse(snap.SdkLevel.Value, out var sdk) ? sdk : 0);
        var tier = TierFor(source, snap.SerialIsPlaceholder);
        var record = new DeviceRecord(source.DeviceId, source.Alias, snap.Manufacturer.Value ?? "Unknown",
            snap.Model.Value ?? "Unknown", snap.SerialIsPlaceholder, tier, firmware, source.Connection, source.IsSimulated);

        _store.EnsureDevice(record);
        ResolvePending(record.DeviceId, snap);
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
            if (research.TryGetValue(row.PackageId, out var payload) && ResearchAdvisor.Deserialize(payload) is { } report)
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
                record.Model, record.Firmware.BuildFingerprint, summary) { BackgroundBlocked = bg };
        }).ToList();

        var identity = record.Tier switch
        {
            IdentityTier.A => "Unique fingerprint and a reliable serial number.",
            IdentityTier.B => "Unique fingerprint, but the serial number is a placeholder shared with other boxes. Doctor Dudu tells your boxes apart by the fingerprint.",
            _ => "Identity is weak or duplicated. Doctor Dudu will read this box but never change it.",
        };
        return new DeviceView(record, snap, apps, identity) { FirmwareChanged = _firmwareChanges.GetValueOrDefault(record.DeviceId) };
    }

    /// <summary>Boxes the owner has allowed changes on. Every other live box is read-only (DD-065).</summary>
    public ChangePermissions Permissions { get; } = new();

    /// <summary>The non-app inputs to the change policy, read fresh each time (DD-065/067/068).</summary>
    private ChangeContext ContextFor(DeviceRecord record, string packageId, PackageObservation? state, string? build,
        IReadOnlySet<string> installed, OwnerDecision? decision = null)
    {
        var entry = _catalogue.Find(packageId);
        return new ChangeContext
        {
            Decision = decision ?? (_store.GetDecisions(record.DeviceId, UserId).TryGetValue(packageId, out var d) ? d.Decision : OwnerDecision.None),
            DeviceAllowsChanges = Permissions.Allows(record.DeviceId),
            HasUnresolvedChange = _store.HasUnresolvedChange(record.DeviceId, packageId),
            NeededByProtectedApp = entry?.NeededBy.Any(n => installed.Contains(n.PackageId) && _catalogue.Find(n.PackageId) is { } dep && (dep.Protected || dep.Risk == RiskTier.Critical)) == true,
            Evidence = entry is null || entry.Evidence.Count == 0 ? EvidenceScope.Unknown : entry.Evidence.Select(e => e.ScopeFor(record.Model, build)).Min(),
            ExactRestoreKnown = state is not null && _store.StateBeforeSwitchOff(record.DeviceId, UserId, packageId, build) is not null,
            Qualified = Permissions.Qualified,
        };
    }

    private ChangeContext ContextFor(DeviceView view, string packageId, PackageObservation? state, string? build) =>
        ContextFor(view.Device, packageId, state, build,
            view.Snapshot.Packages.Where(p => p.State is { Installed: true }).Select(p => p.PackageId).ToHashSet(StringComparer.Ordinal));

    private ChangeTarget TargetFor(DeviceRecord record) =>
        record.IsSimulated || _changes is null ? ChangeTarget.Demo
        : record.Tier == IdentityTier.C ? ChangeTarget.LiveWithoutIdentity
        : ChangeTarget.Live;

    public void SetDecision(Guid deviceId, string packageId, OwnerDecision decision) =>
        _store.SetDecision(deviceId, UserId, packageId, decision);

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
    public async Task<DeviceView> ResearchAllAsync(DeviceView view, IProgress<(int Done, int Total, string PackageId)>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (!FetchSettings.Enabled) return view;
        var targets = view.Apps.Where(a => a.Recommendation.Suggestion == SuggestedDecision.Investigate && a.Status == ObservationStatus.Observed
                && a.Decision == OwnerDecision.None && a.State?.EnabledState != EnabledState.DisabledUser)
            .Select(a => a.PackageId).ToList();
        var cache = new Dictionary<string, FetchResult>(StringComparer.Ordinal);
        for (var i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((i, targets.Count, targets[i]));
            var report = await WebResearch.RunAsync(_fetcher, targets[i], view.Device.Model, _clock, ct, cache).ConfigureAwait(false);
            _store.SaveResearch(view.Device.DeviceId, UserId, targets[i], report.At, ResearchAdvisor.Serialize(report));
        }
        progress?.Report((targets.Count, targets.Count, ""));
        return Build(view.Device, view.Snapshot);
    }

    /// <summary>Looks one app up and keeps the result, so its recommendation can update.</summary>
    public async Task<DeviceView> ResearchOneAsync(DeviceView view, string packageId, CancellationToken ct)
    {
        var report = await WebResearch.RunAsync(_fetcher, packageId, view.Device.Model, _clock, ct).ConfigureAwait(false);
        if (FetchSettings.Enabled) _store.SaveResearch(view.Device.DeviceId, UserId, packageId, report.At, ResearchAdvisor.Serialize(report));
        return Build(view.Device, view.Snapshot);
    }

    public void Dispose() => _store.Dispose();

    private void ResolvePending(Guid deviceId, DeviceSnapshot snap)
    {
        foreach (var p in _store.PendingChanges(deviceId))
        {
            var row = snap.Packages.FirstOrDefault(r => r.PackageId == p.PackageId);
            if (p.Kind == ChangeKind.Background)
            {
                if (snap.BackgroundBlocked?.Value is not { } set) continue;
                var blockedNow = set.Contains(p.PackageId);
                var wanted = (BackgroundMode)(int)p.To == BackgroundMode.Ignore;
                _store.RecordChangeOutcome(p.Nonce, blockedNow == wanted ? ChangeOutcomeKind.Done : ChangeOutcomeKind.NotMade,
                    (EnabledState)(int)(blockedNow ? BackgroundMode.Ignore : (BackgroundMode)(int)p.To),
                    blockedNow == wanted ? $"Confirmed on a later read: {p.PackageId} is {(blockedNow ? "kept out of" : "allowed in")} the background."
                        : $"Confirmed on a later read: {p.PackageId} did not change.");
                continue;
            }
            // An app missing from the list proves nothing unless the list was read cleanly in full (DD-068).
            if (row is null && !snap.InventoryComplete) continue;
            if (row is not null && row.Status != ObservationStatus.Observed) continue;
            if (p.Kind != ChangeKind.State)
            {
                var installed = row?.State?.Installed;
                var done = p.Kind == ChangeKind.Remove ? row is null || installed == false : installed == true;
                var notMade = p.Kind == ChangeKind.Remove ? installed == true : installed == false || row is null;
                if (done) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.Done, row?.State?.EnabledState, $"Confirmed on a later read: {p.PackageId} was {(p.Kind == ChangeKind.Remove ? "removed" : "put back")}.");
                else if (notMade) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.NotMade, row?.State?.EnabledState, $"Confirmed on a later read: {p.PackageId} did not change.");
                continue;
            }
            if (row is null) continue; // a state change cannot be settled by an app that is gone
            var now = row.State?.EnabledState;
            if (now == p.To) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.Done, now, $"Confirmed on a later read: {p.PackageId} is {EnabledStateText.Describe(now.Value).ToLowerInvariant()}.");
            else if (now == p.From) _store.RecordChangeOutcome(p.Nonce, ChangeOutcomeKind.NotMade, now, $"Confirmed on a later read: {p.PackageId} did not change.");
        }
    }
}
