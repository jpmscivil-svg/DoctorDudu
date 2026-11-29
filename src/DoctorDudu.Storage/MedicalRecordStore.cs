using System.Globalization;
using DoctorDudu.Domain;

namespace DoctorDudu.Storage;

public enum RecordEventKind
{
    Enrolled,
    SnapshotTaken,
    FirmwareObserved,
    DecisionRecorded,
    DecisionCleared,
    Note,
    ChangeRequested,
    ChangeDone,
    ChangeNotMade,
    ChangeUnknown,
    /// <summary>Box-wide maintenance such as freeing app caches.</summary>
    Maintenance,
    /// <summary>What a later read showed about an unsettled change (observed, not verified).</summary>
    ChangeObserved,
}

public enum ChangeOutcomeKind
{
    /// <summary>Read back and confirmed.</summary>
    Done,
    /// <summary>Confirmed not to have happened (refused by the box's own check, or read back unchanged).</summary>
    NotMade,
    /// <summary>Could not be confirmed either way. Never retried automatically.</summary>
    Unknown,
    /// <summary>A later read shows the requested state. Not proof that Doctor Dudu's command caused it, so never an exact-restore record (DD-108).</summary>
    ObservedTarget,
    /// <summary>A later read shows the state from before the attempt.</summary>
    ObservedBefore,
    /// <summary>A later read shows neither: left unresolved for the owner, never guessed.</summary>
    Conflict,
}

/// <summary>What a change was. For Background, from/to hold a <see cref="BackgroundMode"/> value (stored as an integer).</summary>
public enum ChangeKind { State, Remove, PutBack, Background }

/// <summary>The exact approved state and action of an intent (v6, typed JSON).</summary>
public sealed record IntentDetail(long? VersionCode, bool Installed, int EnabledValue, string Action)
{
    /// <summary>Which install of the app the change was for (hashed install evidence, DD-117). Null in older records.</summary>
    public string? InstallFingerprint { get; init; }
}

public sealed record PendingChange(string Nonce, Guid DeviceId, int UserId, string PackageId, EnabledState From, EnabledState To, DateTimeOffset RequestedAt, ChangeKind Kind = ChangeKind.State)
{
    /// <summary>The firmware the change was attempted on (null for records older than v5).</summary>
    public string? Build { get; init; }
    public IntentDetail? Detail { get; init; }
}

public sealed record RecordEvent(long Sequence, Guid DeviceId, DateTimeOffset At, RecordEventKind Kind, string Summary, string? Detail);

public sealed record StoredDecision(Guid DeviceId, int UserId, string PackageId, OwnerDecision Decision, DateTimeOffset DecidedAt, string? Note);

/// <summary>
/// The device medical record: devices, owner decisions and an append-only timeline. Timeline rows cannot
/// be updated, and can only be deleted by the explicit retention routine. Nothing here talks to a device.
/// Never store serials, Android IDs, fingerprints of identifiers, IPs or SSIDs in these tables.
/// </summary>
public sealed class MedicalRecordStore : IDisposable
{
    public const int SchemaVersion = 6;

    private readonly SqliteDatabase _db;
    private readonly TimeProvider _clock;

    public MedicalRecordStore(string path, TimeProvider clock)
    {
        _clock = clock;
        _db = SqliteDatabase.Open(path);
        Migrate();
    }

    public DurabilityCheck Durability => _db.ReadDurability();

    private void Migrate()
    {
        _db.InTransaction(() =>
        {
            _db.Execute("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);");
            var current = _db.Scalar("SELECT MAX(version) FROM schema_version;") as long?;
            if (current is null)
            {
                _db.Execute("""
                    CREATE TABLE devices (
                        device_id TEXT PRIMARY KEY,
                        alias TEXT NOT NULL,
                        manufacturer TEXT NOT NULL,
                        model TEXT NOT NULL,
                        tier TEXT NOT NULL,
                        simulated INTEGER NOT NULL,
                        created_at TEXT NOT NULL);
                    """);
                _db.Execute("""
                    CREATE TABLE events (
                        seq INTEGER PRIMARY KEY AUTOINCREMENT,
                        device_id TEXT NOT NULL REFERENCES devices(device_id),
                        at TEXT NOT NULL,
                        kind TEXT NOT NULL,
                        summary TEXT NOT NULL,
                        detail TEXT);
                    """);
                _db.Execute("""
                    CREATE TABLE decisions (
                        device_id TEXT NOT NULL REFERENCES devices(device_id),
                        user_id INTEGER NOT NULL,
                        package_id TEXT NOT NULL,
                        decision TEXT NOT NULL,
                        decided_at TEXT NOT NULL,
                        note TEXT,
                        PRIMARY KEY (device_id, user_id, package_id));
                    """);
                _db.Execute("CREATE TABLE retention_gate (open INTEGER NOT NULL);");
                _db.Execute("INSERT INTO retention_gate (open) VALUES (0);");
                _db.Execute("""
                    CREATE TRIGGER events_no_update BEFORE UPDATE ON events
                    BEGIN SELECT RAISE(ABORT, 'medical record events are append-only'); END;
                    """);
                _db.Execute("""
                    CREATE TRIGGER events_no_delete BEFORE DELETE ON events
                    WHEN (SELECT open FROM retention_gate) = 0
                    BEGIN SELECT RAISE(ABORT, 'events can only be removed by the retention policy'); END;
                    """);
                _db.Execute("INSERT INTO schema_version (version) VALUES (1);");
                current = 1;
            }
            if (current is null or 1)
            {
                // v2: guarded changes. The intent is written (and synced) before anything is sent to a box.
                _db.Execute("""
                    CREATE TABLE change_intents (
                        nonce TEXT PRIMARY KEY,
                        device_id TEXT NOT NULL REFERENCES devices(device_id),
                        user_id INTEGER NOT NULL,
                        package_id TEXT NOT NULL,
                        from_state INTEGER NOT NULL,
                        to_state INTEGER NOT NULL,
                        requested_at TEXT NOT NULL);
                    """);
                _db.Execute("""
                    CREATE TABLE change_outcomes (
                        nonce TEXT PRIMARY KEY REFERENCES change_intents(nonce),
                        outcome TEXT NOT NULL,
                        observed_state INTEGER,
                        message TEXT NOT NULL,
                        recorded_at TEXT NOT NULL);
                    """);
                foreach (var t in new[] { "change_intents", "change_outcomes" })
                {
                    _db.Execute($"CREATE TRIGGER {t}_no_update BEFORE UPDATE ON {t} BEGIN SELECT RAISE(ABORT, 'change history is append-only'); END;");
                    _db.Execute($"CREATE TRIGGER {t}_no_delete BEFORE DELETE ON {t} BEGIN SELECT RAISE(ABORT, 'change history is append-only'); END;");
                }
                _db.Execute("INSERT INTO schema_version (version) VALUES (2);");
                current = 2;
            }
            if (current == 2)
            {
                // v3: the latest online research per app (public quotes only; replaced on each look-up).
                _db.Execute("""
                    CREATE TABLE research (
                        device_id TEXT NOT NULL REFERENCES devices(device_id),
                        user_id INTEGER NOT NULL,
                        package_id TEXT NOT NULL,
                        researched_at TEXT NOT NULL,
                        payload TEXT NOT NULL,
                        PRIMARY KEY (device_id, user_id, package_id));
                    """);
                _db.Execute("INSERT INTO schema_version (version) VALUES (3);");
                current = 3;
            }
            if (current == 3)
            {
                // v4: what kind of change an intent is: an enabled-state change, a removal, or putting a removed app back.
                _db.Execute("ALTER TABLE change_intents ADD COLUMN action TEXT NOT NULL DEFAULT 'State';");
                _db.Execute("INSERT INTO schema_version (version) VALUES (4);");
                current = 4;
            }
            if (current == 4)
            {
                // v5 (DD-067/068): the firmware each change was made on (older rows: unknown, so never used for an exact
                // restore), and append-only reconciliations, so an UNKNOWN outcome can later be settled by what a read shows.
                _db.Execute("ALTER TABLE change_intents ADD COLUMN build TEXT;");
                _db.Execute("""
                    CREATE TABLE change_reconciliations (
                        seq INTEGER PRIMARY KEY AUTOINCREMENT,
                        nonce TEXT NOT NULL REFERENCES change_intents(nonce),
                        outcome TEXT NOT NULL,
                        observed_state INTEGER,
                        message TEXT NOT NULL,
                        recorded_at TEXT NOT NULL);
                    """);
                _db.Execute("CREATE TRIGGER change_reconciliations_no_update BEFORE UPDATE ON change_reconciliations BEGIN SELECT RAISE(ABORT, 'change history is append-only'); END;");
                _db.Execute("CREATE TRIGGER change_reconciliations_no_delete BEFORE DELETE ON change_reconciliations BEGIN SELECT RAISE(ABORT, 'change history is append-only'); END;");
                _db.Execute("INSERT INTO schema_version (version) VALUES (5);");
                current = 5;
            }
            if (current == 5)
            {
                // v6: a typed detail per intent (exact approved state and action, JSON), so reconciliation can match
                // what was approved, not just a from/to pair. Older rows keep NULL and are never used for an exact restore.
                _db.Execute("ALTER TABLE change_intents ADD COLUMN detail TEXT;");
                _db.Execute("INSERT INTO schema_version (version) VALUES (?);", SchemaVersion);
            }
            else if (current != SchemaVersion)
            {
                throw new StorageException($"Unsupported schema version {current}.");
            }
            return 0;
        });
    }

    public void EnsureDevice(DeviceRecord device)
    {
        var id = device.DeviceId.ToString("D");
        _db.InTransaction(() =>
        {
            if (_db.Scalar("SELECT 1 FROM devices WHERE device_id = ?;", id) is null)
            {
                _db.Execute("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, ?);",
                    id, device.Alias, device.Manufacturer, device.Model, device.Tier.ToString(), device.IsSimulated, Now());
                Append(device.DeviceId, RecordEventKind.Enrolled,
                    device.IsSimulated ? $"{device.Alias} added (simulated demo device)" : $"{device.Alias} enrolled", null);
            }
            return 0;
        });
    }

    /// <summary>Logs a scan. Returns the previous firmware fingerprint when this scan found different firmware, else null.</summary>
    public string? RecordSnapshot(Guid deviceId, FirmwareEpoch firmware, int packageCount, int unresolvedCount)
    {
        string? changedFrom = null;
        _db.InTransaction(() =>
        {
            var lastFirmware = _db.Scalar(
                "SELECT detail FROM events WHERE device_id = ? AND kind = ? ORDER BY seq DESC LIMIT 1;",
                deviceId.ToString("D"), RecordEventKind.FirmwareObserved.ToString()) as string;
            if (lastFirmware is not null && lastFirmware != firmware.BuildFingerprint) changedFrom = lastFirmware;
            if (lastFirmware != firmware.BuildFingerprint)
                Append(deviceId, RecordEventKind.FirmwareObserved,
                    lastFirmware is null ? $"Firmware recorded: {firmware.Short}" : $"Firmware changed: now {firmware.Short}. Earlier plans and exact-build evidence no longer apply.",
                    firmware.BuildFingerprint);
            Append(deviceId, RecordEventKind.SnapshotTaken,
                $"Scan: {packageCount} packages read, {unresolvedCount} could not be read cleanly", null);
            return 0;
        });
        return changedFrom;
    }

    /// <summary>For each app, the last change Doctor Dudu confirmed (kind and target state), so a firmware update that undid it can be noticed.</summary>
    public IReadOnlyDictionary<string, (ChangeKind Kind, EnabledState To)> LastConfirmedChanges(Guid deviceId, int userId)
    {
        var result = new Dictionary<string, (ChangeKind, EnabledState)>(StringComparer.Ordinal);
        foreach (var r in _db.Query("""
                SELECT i.package_id, i.action, i.to_state FROM change_intents i JOIN change_outcomes o ON o.nonce = i.nonce
                WHERE i.device_id = ? AND i.user_id = ? AND o.outcome = 'Done' ORDER BY i.requested_at;
                """, deviceId.ToString("D"), userId))
            result[(string)r[0]!] = (Enum.TryParse<ChangeKind>((string)r[1]!, out var k) ? k : ChangeKind.State, (EnabledState)(long)r[2]!);
        return result;
    }

    public void SetDecision(Guid deviceId, int userId, string packageId, OwnerDecision decision, string? note = null)
    {
        PackageId.Require(packageId);
        var id = deviceId.ToString("D");
        _db.InTransaction(() =>
        {
            if (decision == OwnerDecision.None)
            {
                _db.Execute("DELETE FROM decisions WHERE device_id = ? AND user_id = ? AND package_id = ?;", id, userId, packageId);
                Append(deviceId, RecordEventKind.DecisionCleared, $"Decision cleared for {packageId}", null);
            }
            else
            {
                _db.Execute("""
                    INSERT INTO decisions VALUES (?, ?, ?, ?, ?, ?)
                    ON CONFLICT(device_id, user_id, package_id) DO UPDATE SET decision = excluded.decision, decided_at = excluded.decided_at, note = excluded.note;
                    """, id, userId, packageId, decision.ToString(), Now(), note);
                var verb = decision == OwnerDecision.Keep ? "Keep" : "Investigate";
                Append(deviceId, RecordEventKind.DecisionRecorded, $"{verb}: {packageId} (no change made to the device)", null);
            }
            return 0;
        });
    }

    public IReadOnlyDictionary<string, StoredDecision> GetDecisions(Guid deviceId, int userId)
    {
        var rows = _db.Query("SELECT package_id, decision, decided_at, note FROM decisions WHERE device_id = ? AND user_id = ?;",
            deviceId.ToString("D"), userId);
        return rows.ToDictionary(
            r => (string)r[0]!,
            r => new StoredDecision(deviceId, userId, (string)r[0]!, Enum.Parse<OwnerDecision>((string)r[1]!),
                DateTimeOffset.Parse((string)r[2]!, CultureInfo.InvariantCulture), r[3] as string),
            StringComparer.Ordinal);
    }

    public IReadOnlyList<RecordEvent> Timeline(Guid deviceId, int limit = 500) =>
        _db.Query("SELECT seq, at, kind, summary, detail FROM events WHERE device_id = ? ORDER BY seq DESC LIMIT ?;",
                deviceId.ToString("D"), limit)
            .Select(r => new RecordEvent((long)r[0]!, deviceId, DateTimeOffset.Parse((string)r[1]!, CultureInfo.InvariantCulture),
                Enum.Parse<RecordEventKind>((string)r[2]!), (string)r[3]!, r[4] as string))
            .ToList();

    /// <summary>Removes timeline events older than the retention period. The only path that may delete events.</summary>
    public int ApplyRetention(TimeSpan keep)
    {
        var cutoff = (_clock.GetUtcNow() - keep).ToString("O", CultureInfo.InvariantCulture);
        return _db.InTransaction(() =>
        {
            _db.Execute("UPDATE retention_gate SET open = 1;");
            var before = (long)_db.Scalar("SELECT COUNT(*) FROM events;")!;
            _db.Execute("DELETE FROM events WHERE at < ?;", cutoff);
            var after = (long)_db.Scalar("SELECT COUNT(*) FROM events;")!;
            _db.Execute("UPDATE retention_gate SET open = 0;");
            return (int)(before - after);
        });
    }

    /// <summary>Records the intent of a change and syncs it to disk before the caller sends anything (WAL + synchronous FULL).</summary>
    public void RecordChangeIntent(string nonce, Guid deviceId, int userId, string packageId, EnabledState from, EnabledState to, string summary,
        ChangeKind kind = ChangeKind.State, string? build = null, IntentDetail? detail = null)
    {
        PackageId.Require(packageId);
        _db.InTransaction(() =>
        {
            _db.Execute("INSERT INTO change_intents (nonce, device_id, user_id, package_id, from_state, to_state, requested_at, action, build, detail) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?);",
                nonce, deviceId.ToString("D"), userId, packageId, (int)from, (int)to, Now(), kind.ToString(), build,
                detail is null ? null : System.Text.Json.JsonSerializer.Serialize(detail));
            Append(deviceId, RecordEventKind.ChangeRequested, summary, nonce);
            return 0;
        });
    }

    public void RecordChangeOutcome(string nonce, ChangeOutcomeKind outcome, EnabledState? observed, string message)
    {
        _db.InTransaction(() =>
        {
            var device = _db.Scalar("SELECT device_id FROM change_intents WHERE nonce = ?;", nonce) as string
                ?? throw new StorageException("No such change.");
            var existing = _db.Scalar("SELECT outcome FROM change_outcomes WHERE nonce = ?;", nonce) as string;
            if (outcome == ChangeOutcomeKind.Conflict && (existing == nameof(ChangeOutcomeKind.Conflict) ||
                _db.Scalar("SELECT COUNT(*) FROM change_reconciliations WHERE nonce = ? AND outcome = 'Conflict';", nonce) is long n && n > 0))
                return 0; // already recorded once; it stays unresolved
            if (existing is null)
                _db.Execute("INSERT INTO change_outcomes VALUES (?, ?, ?, ?, ?);", nonce, outcome.ToString(), observed is null ? null : (int)observed, message, Now());
            else if (existing is nameof(ChangeOutcomeKind.Unknown) or nameof(ChangeOutcomeKind.Conflict) && outcome != ChangeOutcomeKind.Unknown)
                // The UNKNOWN stays on the record; what a later read showed is added beside it (DD-068).
                _db.Execute("INSERT INTO change_reconciliations (nonce, outcome, observed_state, message, recorded_at) VALUES (?, ?, ?, ?, ?);",
                    nonce, outcome.ToString(), observed is null ? null : (int)observed, message, Now());
            else
                throw new StorageException("This change already has an outcome.");
            Append(Guid.Parse(device), outcome switch
            {
                ChangeOutcomeKind.Done => RecordEventKind.ChangeDone,
                ChangeOutcomeKind.NotMade => RecordEventKind.ChangeNotMade,
                ChangeOutcomeKind.ObservedTarget or ChangeOutcomeKind.ObservedBefore or ChangeOutcomeKind.Conflict => RecordEventKind.ChangeObserved,
                _ => RecordEventKind.ChangeUnknown,
            }, message, nonce);
            return 0;
        });
    }

    /// <summary>
    /// Changes not settled yet: no outcome at all (the app closed mid-change), or UNKNOWN with nothing a later read
    /// has settled (DD-068). Each is resolved by a later read that shows the state, or stays pending.
    /// </summary>
    public IReadOnlyList<PendingChange> PendingChanges(Guid deviceId) =>
        _db.Query("""
                SELECT i.nonce, i.user_id, i.package_id, i.from_state, i.to_state, i.requested_at, i.action, i.build, i.detail FROM change_intents i
                LEFT JOIN change_outcomes o ON o.nonce = i.nonce
                WHERE i.device_id = ? AND (o.nonce IS NULL OR (o.outcome IN ('Unknown', 'Conflict') AND NOT EXISTS (SELECT 1 FROM change_reconciliations r WHERE r.nonce = i.nonce AND r.outcome <> 'Conflict')))
                ORDER BY i.requested_at;
                """, deviceId.ToString("D"))
            .Select(r => new PendingChange((string)r[0]!, deviceId, (int)(long)r[1]!, (string)r[2]!, (EnabledState)(long)r[3]!, (EnabledState)(long)r[4]!,
                DateTimeOffset.Parse((string)r[5]!, CultureInfo.InvariantCulture),
                Enum.TryParse<ChangeKind>((string)r[6]!, out var k) ? k : ChangeKind.State)
            {
                Build = r[7] as string,
                Detail = r[8] is string json ? System.Text.Json.JsonSerializer.Deserialize<IntentDetail>(json) : null,
            })
            .ToList();

    /// <summary>
    /// The state an app had before Doctor Dudu switched it off, only when that is exactly known (DD-067): the latest
    /// state change for the app was that switch-off, it was confirmed, and it was made on this firmware.
    /// Otherwise null, and switching back on uses Android's default and says so.
    /// </summary>
    public EnabledState? StateBeforeSwitchOff(Guid deviceId, int userId, string packageId, string? build, string? installFingerprint = null)
    {
        // Exact only for the same install of the app (DD-117): a record without install evidence, or for another install, is never used.
        if (build is null || installFingerprint is null) return null;
        var row = _db.Query("""
            SELECT i.from_state, i.to_state, i.build,
                   COALESCE((SELECT r.outcome FROM change_reconciliations r WHERE r.nonce = i.nonce ORDER BY r.seq DESC LIMIT 1), o.outcome),
                   i.detail
            FROM change_intents i JOIN change_outcomes o ON o.nonce = i.nonce
            WHERE i.device_id = ? AND i.user_id = ? AND i.package_id = ? AND i.action = 'State'
            ORDER BY i.requested_at DESC LIMIT 1;
            """, deviceId.ToString("D"), userId, packageId).FirstOrDefault();
        var detail = row?[4] is string json ? System.Text.Json.JsonSerializer.Deserialize<IntentDetail>(json) : null;
        return row is not null && row[0] is long from && row[1] is long to && to == (long)EnabledState.DisabledUser
               && row[2] as string == build && row[3] as string == nameof(ChangeOutcomeKind.Done)
               && detail?.InstallFingerprint is { } recorded && recorded == installFingerprint
            ? (EnabledState)from : null;
    }

    /// <summary>True if an earlier change to this app has no settled outcome (blocks further changes to it).</summary>
    public bool HasUnresolvedChange(Guid deviceId, string packageId) => PendingChanges(deviceId).Any(p => p.PackageId == packageId);

    /// <summary>The background mode an app had before Doctor Dudu last kept it out of the background (confirmed changes only).</summary>
    public BackgroundMode? ModeBeforeBlock(Guid deviceId, int userId, string packageId, string? build)
    {
        // Only the latest background change, confirmed, on this firmware (DD-090).
        if (build is null) return null;
        var row = _db.Query("""
            SELECT i.from_state, i.to_state, i.build, o.outcome FROM change_intents i JOIN change_outcomes o ON o.nonce = i.nonce
            WHERE i.device_id = ? AND i.user_id = ? AND i.package_id = ? AND i.action = 'Background'
            ORDER BY i.requested_at DESC LIMIT 1;
            """, deviceId.ToString("D"), userId, packageId).FirstOrDefault();
        return row is not null && row[0] is long from && row[1] is long to && to == (long)BackgroundMode.Ignore && row[2] as string == build
               && row[3] as string == nameof(ChangeOutcomeKind.Done) && Enum.IsDefined((BackgroundMode)from) ? (BackgroundMode)from : null;
    }

    /// <summary>Logs box-wide maintenance (e.g. freeing app caches) on the timeline.</summary>
    public void RecordMaintenance(Guid deviceId, string summary) =>
        _db.InTransaction(() => { Append(deviceId, RecordEventKind.Maintenance, summary, null); return 0; });

    /// <summary>Keeps the latest research for one app (public quotes and source outcomes, as JSON).</summary>
    public void SaveResearch(Guid deviceId, int userId, string packageId, DateTimeOffset at, string payload)
    {
        PackageId.Require(packageId);
        _db.Execute("""
            INSERT INTO research VALUES (?, ?, ?, ?, ?)
            ON CONFLICT(device_id, user_id, package_id) DO UPDATE SET researched_at = excluded.researched_at, payload = excluded.payload;
            """, deviceId.ToString("D"), userId, packageId, at.ToString("O", CultureInfo.InvariantCulture), payload);
    }

    public IReadOnlyDictionary<string, string> LoadResearch(Guid deviceId, int userId) =>
        _db.Query("SELECT package_id, payload FROM research WHERE device_id = ? AND user_id = ?;", deviceId.ToString("D"), userId)
            .ToDictionary(r => (string)r[0]!, r => (string)r[1]!, StringComparer.Ordinal);

    public void BackupTo(string path) => _db.BackupTo(path);

    /// <summary>Test hook: attempts a forbidden edit so tests can prove the trigger blocks it.</summary>
    internal void TryRewriteHistoryForTest(long seq) => _db.Execute("UPDATE events SET summary = 'edited' WHERE seq = ?;", seq);

    internal void TryDeleteHistoryForTest(long seq) => _db.Execute("DELETE FROM events WHERE seq = ?;", seq);

    private void Append(Guid deviceId, RecordEventKind kind, string summary, string? detail) =>
        _db.Execute("INSERT INTO events (device_id, at, kind, summary, detail) VALUES (?, ?, ?, ?, ?);",
            deviceId.ToString("D"), Now(), kind.ToString(), summary, detail);

    private string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    public void Dispose() => _db.Dispose();
}
