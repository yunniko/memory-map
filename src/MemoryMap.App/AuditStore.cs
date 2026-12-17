using System.Runtime.Versioning;
using MemoryMap.Core;
using MemoryMap.Windows;
using Microsoft.Data.Sqlite;

namespace MemoryMap.App;

internal sealed record AuditOptions(int Seconds = 60, int Days = 14, int MiB = 2048, bool Tags = false);
internal sealed record Frame(long Id, string Boot, MemorySnapshot Sample, Dictionary<int, string> Paths, string Mark);
internal sealed record Stamp(long Id, long Ms, string Mark)
{
    public override string ToString() => $"{DateTimeOffset.FromUnixTimeMilliseconds(Ms).LocalDateTime:yyyy-MM-dd HH:mm:ss}   {Mark}";
}

[SupportedOSPlatform("windows")]
internal sealed partial class AuditStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly string _file;
    private readonly WindowsProcessPaths _paths = new();

    static AuditStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    public AuditStore(string folder, bool initialize = true)
    {
        Directory.CreateDirectory(folder);
        _file = Path.Combine(folder, "audit-v1.sqlite");
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString());
        try
        {
            _db.Open();
            Run("PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA cache_size=-2048;");
            if (initialize)
            {
                Run("""
                    PRAGMA auto_vacuum=INCREMENTAL;
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=FULL;
                    PRAGMA wal_autocheckpoint=256;
                    PRAGMA journal_size_limit=1048576;
                    CREATE TABLE IF NOT EXISTS snap(
                      id INTEGER PRIMARY KEY AUTOINCREMENT, ms INTEGER, boot TEXT, mark TEXT, seconds INTEGER,
                      total INTEGER, available INTEGER, used INTEGER, committed INTEGER, ceiling INTEGER,
                      paged INTEGER, resident INTEGER, nonpaged INTEGER, cache INTEGER, driver INTEGER,
                      code INTEGER, modified INTEGER, standby INTEGER, free INTEGER, privateWS INTEGER,
                      privateBytes INTEGER, handles INTEGER, threads INTEGER, processes INTEGER, uptime INTEGER, tagState TEXT);
                    CREATE INDEX IF NOT EXISTS timeline ON snap(ms);
                    CREATE TABLE IF NOT EXISTS instance(
                      iid INTEGER PRIMARY KEY, boot TEXT, pid INTEGER, start INTEGER, parent INTEGER,
                      image TEXT, path TEXT, kind INTEGER, UNIQUE(boot,pid,start));
                    CREATE INDEX IF NOT EXISTS byImage ON instance(image);
                    CREATE TABLE IF NOT EXISTS reading(
                      sid INTEGER REFERENCES snap ON DELETE CASCADE, iid INTEGER REFERENCES instance,
                      pws INTEGER, ws INTEGER, pb INTEGER, peak INTEGER, handles INTEGER, threads INTEGER,
                      cpu INTEGER, ioRead INTEGER, ioWrite INTEGER, PRIMARY KEY(sid,iid)) WITHOUT ROWID;
                    CREATE INDEX IF NOT EXISTS lifetimes ON reading(iid,sid);
                    CREATE TABLE IF NOT EXISTS tag(
                      sid INTEGER REFERENCES snap ON DELETE CASCADE, name TEXT, pool TEXT,
                      allocs INTEGER, frees INTEGER, bytes INTEGER, PRIMARY KEY(sid,name,pool)) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS config(seconds INTEGER,days INTEGER,mib INTEGER,tags INTEGER);
                    """);
            }
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    private SqliteCommand Command(string sql, params object?[] values)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
        {
            c.Parameters.AddWithValue("@p" + i, values[i] ?? DBNull.Value);
        }
        return c;
    }

    private void Run(string sql, params object?[] values)
    {
        using var c = Command(sql, values);
        c.ExecuteNonQuery();
    }

    internal long Number(string sql, params object?[] values)
    {
        using var c = Command(sql, values);
        return Convert.ToInt64(c.ExecuteScalar());
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params object?[] values)
    {
        using var c = Command(sql, values);
        using var r = c.ExecuteReader();
        var rows = new List<T>();
        while (r.Read())
        {
            rows.Add(read(r));
        }
        return rows;
    }

    public AuditOptions Options => Query("SELECT * FROM config", r =>
        new AuditOptions(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetBoolean(3))).FirstOrDefault() ?? new();

    public void Configure(AuditOptions o)
    {
        if (o.Seconds is not (5 or 15 or 30 or 60 or 300 or 900) || o.Days is < 0 or > 36500 || o.MiB is < 32 or > 1000000)
        {
            throw new ArgumentException("Invalid interval, days (0–36500) or size (32–1000000 MiB)");
        }
        Run("INSERT OR REPLACE INTO config(rowid,seconds,days,mib,tags) VALUES(1,@p0,@p1,@p2,@p3)", o.Seconds, o.Days, o.MiB, o.Tags);
    }

    public long Disk => new[] { "", "-wal", "-shm" }.Sum(s => new FileInfo(_file + s) is { Exists: true } f ? f.Length : 0);

    private static void Bind(SqliteCommand c, params object[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            c.Parameters[i].Value = values[i];
        }
    }

    public long Write(MemorySnapshot sample, string boot, AuditOptions o, string mark = "", List<PoolEntry>? tags = null, string tagState = "off")
    {
        var s = sample.System;
        var ps = sample.Processes;
        long K(string id) => s.Kernel.Single(x => x.Id == id).Bytes;
        var standby = s.AvailableNamed.Single(x => x.Id == "standby").Bytes;
        var ms = sample.Taken.ToUnixTimeMilliseconds();
        Run("BEGIN IMMEDIATE");
        try
        {
            Run("""
                INSERT INTO snap VALUES(NULL,@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,
                @p12,@p13,@p14,@p15,@p16,@p17,@p18,@p19,@p20,@p21,@p22,@p23,@p24)
                """, ms, boot, mark, o.Seconds, s.TotalPhysical, s.Available, s.Used, s.CommitTotal, s.CommitLimit,
                s.PagedTotal, K("paged-pool"), K("nonpaged-pool"), K("file-cache"), K("driver-code"), K("kernel-code"),
                s.InUseNamed.Single(x => x.Id == "modified").Bytes, standby, s.Available >= standby ? s.Available - standby : null,
                ps.Sum(p => p.PrivateWorkingSet), ps.Sum(p => p.PrivateCommit), ps.Sum(p => (long)p.Handles),
                ps.Sum(p => (long)p.Threads), ps.Count, (long)s.Uptime.TotalMilliseconds, tagState);
            var id = Number("SELECT last_insert_rowid()");
            using var find = Command("SELECT iid FROM instance WHERE boot=@p0 AND pid=@p1 AND start=@p2", boot, 0, 0L);
            using var add = Command("INSERT INTO reading VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10)", new object?[11]);
            foreach (var p in ps)
            {
                Bind(find, boot, p.Pid, p.StartTime.ToFileTime());
                if (find.ExecuteScalar() is not long iid)
                {
                    Run("INSERT INTO instance VALUES(NULL,@p0,@p1,@p2,@p3,@p4,@p5,@p6)", boot, p.Pid, p.StartTime.ToFileTime(),
                        p.ParentPid, p.ImageName, _paths.PathOf(p) ?? "", (int)p.Kind);
                    iid = Number("SELECT last_insert_rowid()");
                }
                Bind(add, id, iid, p.PrivateWorkingSet, p.WorkingSet, p.PrivateCommit, p.Peak, p.Handles, p.Threads, p.CpuTicks, p.ReadBytes, p.WriteBytes);
                add.ExecuteNonQuery();
            }
            if (tags != null)
            {
                using var insert = Command("INSERT INTO tag VALUES(@p0,@p1,@p2,@p3,@p4,@p5)", new object?[6]);
                foreach (var t in tags)
                {
                    Bind(insert, id, t.Tag, t.Pool, t.Allocs, t.Frees, t.Bytes);
                    insert.ExecuteNonQuery();
                }
            }
            var removed = o.Days > 0 && Number("SELECT EXISTS(SELECT 1 FROM snap WHERE mark='' AND ms<@p0)", ms - o.Days * 86400000L) != 0;
            if (removed)
            {
                Run("DELETE FROM snap WHERE mark='' AND ms<@p0", ms - o.Days * 86400000L);
            }
            var limit = o.MiB * 1048576L / Number("PRAGMA page_size");
            if (Number("PRAGMA page_count") - Number("PRAGMA freelist_count") > limit)
            {
                do
                {
                    Run("DELETE FROM snap WHERE id IN (SELECT id FROM snap WHERE mark='' AND id<>@p0 ORDER BY ms LIMIT 16)", id);
                    if (Number("SELECT changes()") == 0)
                    {
                        throw new IOException("Storage full. Increase MiB or unpin checkpoints.");
                    }
                    removed = true;
                } while (Number("PRAGMA page_count") - Number("PRAGMA freelist_count") > limit * 95 / 100);
            }
            if (removed)
            {
                Run("DELETE FROM instance WHERE NOT EXISTS(SELECT 1 FROM reading WHERE reading.iid=instance.iid)");
            }
            Run("COMMIT");
            return id;
        }
        catch
        {
            Run("ROLLBACK");
            throw;
        }
    }

    public void Dispose() => _db.Dispose();
}
