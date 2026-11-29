using DoctorDudu.Domain;
using DoctorDudu.Storage;

namespace DoctorDudu.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dd-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

public static class StorageTests
{
    private static readonly DeviceRecord Box = new(Guid.Parse("0d0c70d0-0000-4000-8000-0000000000c1"), "Test Box", "Synthetic", "DD-Test",
        true, IdentityTier.B, new FirmwareEpoch("syn/test:9/T/1:user/release-keys", "9", 28), ConnectionKind.Simulated, true);

    [Test("E8-sim")]
    public static void E8_every_connection_reads_back_wal_full_and_foreign_keys()
    {
        using var dir = new TempDir();
        using var db = SqliteDatabase.Open(dir.File("a.db"));
        Check.True(db.Durability.IsCompliant, db.Durability.ToString());
        Check.Equal("wal", db.Durability.JournalMode);
        Check.Equal(2L, db.Durability.Synchronous);
        Check.Equal(1L, db.Durability.ForeignKeys);
        using var second = SqliteDatabase.Open(dir.File("a.db"));
        Check.True(second.Durability.IsCompliant, "second connection also set and verified");
    }

    [Test("E8-sim")]
    public static void E8_in_memory_and_uri_databases_are_refused()
    {
        Check.Throws<StorageException>(() => SqliteDatabase.Open(":memory:"));
        Check.Throws<StorageException>(() => SqliteDatabase.Open("file:x.db?mode=memory"));
    }

    [Test("E8-sim")]
    public static void Medical_record_history_is_append_only_except_retention()
    {
        using var dir = new TempDir();
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var store = new MedicalRecordStore(dir.File("r.db"), clock);
        store.EnsureDevice(Box);
        var seq = store.Timeline(Box.DeviceId).Single().Sequence;
        Check.Throws<StorageException>(() => store.TryRewriteHistoryForTest(seq), "update blocked");
        Check.Throws<StorageException>(() => store.TryDeleteHistoryForTest(seq), "delete blocked");
        clock.Now = clock.Now.AddDays(400);
        store.SetDecision(Box.DeviceId, 0, "com.demo.app", OwnerDecision.Keep);
        Check.Equal(1, store.ApplyRetention(TimeSpan.FromDays(365)), "only the old event removed");
        Check.Equal(1, store.Timeline(Box.DeviceId).Count);
        Check.Throws<StorageException>(() => store.TryDeleteHistoryForTest(store.Timeline(Box.DeviceId)[0].Sequence), "gate closed again");
    }

    [Test]
    public static void Decisions_persist_across_reopen_and_record_history()
    {
        using var dir = new TempDir();
        var path = dir.File("d.db");
        using (var store = new MedicalRecordStore(path, TimeProvider.System))
        {
            store.EnsureDevice(Box);
            store.SetDecision(Box.DeviceId, 0, "com.demo.app", OwnerDecision.Investigate);
            store.SetDecision(Box.DeviceId, 0, "com.demo.app", OwnerDecision.Keep);
            store.SetDecision(Box.DeviceId, 0, "com.demo.other", OwnerDecision.Keep);
            store.SetDecision(Box.DeviceId, 0, "com.demo.other", OwnerDecision.None);
        }
        using var reopened = new MedicalRecordStore(path, TimeProvider.System);
        var decisions = reopened.GetDecisions(Box.DeviceId, 0);
        Check.Equal(1, decisions.Count);
        Check.Equal(OwnerDecision.Keep, decisions["com.demo.app"].Decision);
        var timeline = reopened.Timeline(Box.DeviceId);
        Check.Equal(5, timeline.Count);
        Check.True(timeline.Where(e => e.Kind == RecordEventKind.DecisionRecorded).All(e => e.Summary.Contains("no change made to the device", StringComparison.Ordinal)), "decisions say no device change");
    }

    [Test("E8-sim")]
    public static void Foreign_keys_are_enforced()
    {
        using var dir = new TempDir();
        using var store = new MedicalRecordStore(dir.File("f.db"), TimeProvider.System);
        Check.Throws<StorageException>(() => store.SetDecision(Guid.NewGuid(), 0, "com.demo.app", OwnerDecision.Keep));
    }

    [Test("E8-sim")]
    public static void Live_backup_through_backup_api_is_consistent_while_wal_is_active()
    {
        using var dir = new TempDir();
        using var store = new MedicalRecordStore(dir.File("live.db"), TimeProvider.System);
        store.EnsureDevice(Box);
        for (var i = 0; i < 50; i++) store.SetDecision(Box.DeviceId, 0, $"com.demo.app{i}", OwnerDecision.Keep);
        Check.True(File.Exists(dir.File("live.db-wal")), "WAL file in use");
        store.BackupTo(dir.File("backup.db"));
        using var copy = new MedicalRecordStore(dir.File("backup.db"), TimeProvider.System);
        Check.Equal(50, copy.GetDecisions(Box.DeviceId, 0).Count);
        Check.Equal(store.Timeline(Box.DeviceId).Count, copy.Timeline(Box.DeviceId).Count);
    }

    [Test]
    public static void Snapshots_record_firmware_changes_once()
    {
        using var dir = new TempDir();
        using var store = new MedicalRecordStore(dir.File("s.db"), TimeProvider.System);
        store.EnsureDevice(Box);
        store.RecordSnapshot(Box.DeviceId, Box.Firmware, 10, 0);
        store.RecordSnapshot(Box.DeviceId, Box.Firmware, 10, 0);
        store.RecordSnapshot(Box.DeviceId, Box.Firmware with { BuildFingerprint = "syn/test:12/T/2:user/release-keys", AndroidRelease = "12" }, 10, 1);
        var fw = store.Timeline(Box.DeviceId).Where(e => e.Kind == RecordEventKind.FirmwareObserved).ToList();
        Check.Equal(2, fw.Count);
        Check.Contains("Firmware changed", fw[0].Summary);
    }
}
