using System.Runtime.InteropServices;
using System.Text;
using static DoctorDudu.Storage.NativeSqlite;

namespace DoctorDudu.Storage;

public sealed class StorageException(string message) : Exception(message);

/// <summary>Durability settings that every writer connection must have (findings DD-031, DD-043, DD-050).</summary>
public sealed record DurabilityCheck(string JournalMode, long Synchronous, long ForeignKeys)
{
    public bool IsCompliant => JournalMode == "wal" && Synchronous == 2 && ForeignKeys == 1;
}

/// <summary>One SQLite connection. Every open sets and then reads back WAL, synchronous=FULL and foreign keys.</summary>
public sealed class SqliteDatabase : IDisposable
{
    private IntPtr _db;
    private readonly object _gate = new();

    public string Path { get; }
    public DurabilityCheck Durability { get; }

    private SqliteDatabase(string path, IntPtr db)
    {
        Path = path;
        _db = db;
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=FULL;");
        Execute("PRAGMA foreign_keys=ON;");
        Durability = ReadDurability();
    }

    public static SqliteDatabase Open(string path)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(':') || path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new StorageException("A real file path is required (no in-memory or URI databases).");
        var rc = sqlite3_open_v2(path, out var db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, IntPtr.Zero);
        if (rc != SQLITE_OK)
        {
            var msg = db != IntPtr.Zero ? Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) : "open failed";
            if (db != IntPtr.Zero) sqlite3_close_v2(db);
            throw new StorageException($"Cannot open database: {msg}");
        }
        var database = new SqliteDatabase(path, db);
        if (!database.Durability.IsCompliant)
        {
            database.Dispose();
            throw new StorageException($"Database durability check failed: {database.Durability}. Refusing to use it.");
        }
        return database;
    }

    public static string LibraryVersion()
    {
        EnsureLoaded();
        return Marshal.PtrToStringUTF8(sqlite3_libversion()) ?? "?";
    }

    public DurabilityCheck ReadDurability() => new(
        (Scalar("PRAGMA journal_mode;") as string ?? "").ToLowerInvariant(),
        Scalar("PRAGMA synchronous;") as long? ?? -1,
        Scalar("PRAGMA foreign_keys;") as long? ?? -1);

    public void Execute(string sql, params object?[] args) => Query(sql, args);

    public object? Scalar(string sql, params object?[] args)
    {
        var rows = Query(sql, args);
        return rows.Count > 0 && rows[0].Length > 0 ? rows[0][0] : null;
    }

    public List<object?[]> Query(string sql, params object?[] args)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_db == IntPtr.Zero, this);
            Check(sqlite3_prepare_v2(_db, sql, -1, out var stmt, IntPtr.Zero), sql);
            try
            {
                for (var i = 0; i < args.Length; i++) Bind(stmt, i + 1, args[i]);
                var rows = new List<object?[]>();
                while (true)
                {
                    var rc = sqlite3_step(stmt);
                    if (rc == SQLITE_DONE) break;
                    if (rc != SQLITE_ROW) Check(rc, sql);
                    var n = sqlite3_column_count(stmt);
                    var row = new object?[n];
                    for (var c = 0; c < n; c++) row[c] = Read(stmt, c);
                    rows.Add(row);
                }
                return rows;
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }
    }

    /// <summary>Runs work inside BEGIN IMMEDIATE ... COMMIT; rolls back on any exception.</summary>
    public T InTransaction<T>(Func<T> work)
    {
        lock (_gate)
        {
            Execute("BEGIN IMMEDIATE;");
            try
            {
                var result = work();
                Execute("COMMIT;");
                return result;
            }
            catch
            {
                Execute("ROLLBACK;");
                throw;
            }
        }
    }

    /// <summary>Consistent live copy through the SQLite backup API (never copy the file while WAL is open).</summary>
    public void BackupTo(string destinationPath)
    {
        using var dest = Open(destinationPath);
        lock (_gate)
        {
            var backup = sqlite3_backup_init(dest._db, "main", _db, "main");
            if (backup == IntPtr.Zero) throw new StorageException("Backup could not start: " + Marshal.PtrToStringUTF8(sqlite3_errmsg(dest._db)));
            var rc = sqlite3_backup_step(backup, -1);
            var finish = sqlite3_backup_finish(backup);
            if (rc != SQLITE_DONE || finish != SQLITE_OK) throw new StorageException($"Backup failed ({rc}/{finish}).");
        }
    }

    private void Bind(IntPtr stmt, int index, object? value)
    {
        var rc = value switch
        {
            null => sqlite3_bind_null(stmt, index),
            long l => sqlite3_bind_int64(stmt, index, l),
            int i => sqlite3_bind_int64(stmt, index, i),
            bool b => sqlite3_bind_int64(stmt, index, b ? 1 : 0),
            double d => sqlite3_bind_double(stmt, index, d),
            string s => BindText(stmt, index, s),
            byte[] bytes => sqlite3_bind_blob(stmt, index, bytes, bytes.Length, Transient),
            _ => throw new ArgumentException($"Unsupported parameter type {value.GetType().Name}."),
        };
        Check(rc, "bind");
    }

    private static int BindText(IntPtr stmt, int index, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        return sqlite3_bind_text(stmt, index, bytes, bytes.Length, Transient);
    }

    private static object? Read(IntPtr stmt, int col) => sqlite3_column_type(stmt, col) switch
    {
        SQLITE_INTEGER => sqlite3_column_int64(stmt, col),
        SQLITE_FLOAT => sqlite3_column_double(stmt, col),
        SQLITE_TEXT => Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, col), sqlite3_column_bytes(stmt, col)),
        SQLITE_BLOB => ReadBlob(stmt, col),
        _ => null,
    };

    private static byte[] ReadBlob(IntPtr stmt, int col)
    {
        var n = sqlite3_column_bytes(stmt, col);
        var data = new byte[n];
        if (n > 0) Marshal.Copy(sqlite3_column_blob(stmt, col), data, 0, n);
        return data;
    }

    private void Check(int rc, string context)
    {
        if (rc == SQLITE_OK || rc == SQLITE_DONE || rc == SQLITE_ROW) return;
        throw new StorageException($"SQLite error {rc}: {Marshal.PtrToStringUTF8(sqlite3_errmsg(_db))} [{context}]");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_db == IntPtr.Zero) return;
            sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
        }
    }
}
