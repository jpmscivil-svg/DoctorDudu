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
    public const int SchemaVersion = 1;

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

    public void RecordSnapshot(Guid deviceId, FirmwareEpoch firmware, int packageCount, int unresolvedCount)
    {
        _db.InTransaction(() =>
        {
            var lastFirmware = _db.Scalar(
                "SELECT detail FROM events WHERE device_id = ? AND kind = ? ORDER BY seq DESC LIMIT 1;",
                deviceId.ToString("D"), RecordEventKind.FirmwareObserved.ToString()) as string;
            if (lastFirmware != firmware.BuildFingerprint)
                Append(deviceId, RecordEventKind.FirmwareObserved,
                    lastFirmware is null ? $"Firmware recorded: {firmware.Short}" : $"Firmware changed: now {firmware.Short}. Earlier plans and exact-build evidence no longer apply.",
                    firmware.BuildFingerprint);
            Append(deviceId, RecordEventKind.SnapshotTaken,
                $"Scan: {packageCount} packages read, {unresolvedCount} could not be read cleanly", null);
            return 0;
        });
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
