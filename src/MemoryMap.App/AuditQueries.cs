using System.Globalization;
using System.Text;
using MemoryMap.Core;
using MemoryMap.Windows;
using Microsoft.Data.Sqlite;

namespace MemoryMap.App;

internal sealed record Trend(string Name, bool SystemMetric, double A, double B, double C, double D, long Count)
{
    public override string ToString() =>
        $"{Name}  ·  {(SystemMetric ? "System" : "Private commit")}  +{(D - A) / 1048576:N1} MiB   |   {A / 1048576:N1} → {B / 1048576:N1} → {C / 1048576:N1} → {D / 1048576:N1} MiB  ·  {Count} samples";
}

internal sealed record PlotPoint(long Ms, long Low, long High, long Last, bool Boot, bool Gap);
internal sealed record Change(string Name, long A, long B, int Before, int After, string Detail = "")
{
    public long Delta => B - A;
    public double Rate => A == 0 ? double.NaN : 100d * Delta / A;
    public string State => Before == 0 ? "NEW" : After == 0 ? "GONE" : $"{Before}→{After}";
}

internal sealed partial class AuditStore
{
    internal static readonly string[] Metrics = ["used", "committed", "available", "standby", "free", "modified", "paged",
        "resident", "nonpaged", "cache", "driver", "code", "privateWS", "privateBytes", "total", "ceiling", "handles", "threads", "processes"];

    public Stamp? Seek(long ms, bool previous = true) => Query(
        previous ? "SELECT id,ms,mark FROM snap WHERE ms<=@p0 ORDER BY ms DESC LIMIT 1"
                 : "SELECT id,ms,mark FROM snap WHERE ms>=@p0 ORDER BY ms LIMIT 1",
        r => new Stamp(r.GetInt64(0), r.GetInt64(1), r.GetString(2)), ms).FirstOrDefault();

    public List<Stamp> Marks() => Query("SELECT id,ms,mark FROM snap WHERE mark<>'' ORDER BY ms DESC LIMIT 500",
        r => new Stamp(r.GetInt64(0), r.GetInt64(1), r.GetString(2)));

    public void Unpin(long id) => Run("UPDATE snap SET mark='' WHERE id=@p0", id);

    public Frame Load(long id)
    {
        var paths = new Dictionary<int, string>();
        var processes = Query("""
            SELECT pid,image,kind,start,pws,ws,pb,parent,path,peak,handles,threads,cpu,ioRead,ioWrite
            FROM reading JOIN instance USING(iid) WHERE sid=@p0
            """, r =>
        {
            paths[r.GetInt32(0)] = r.GetString(8);
            return new ProcessSample(r.GetInt32(0), r.GetString(1), (ProcessKind)r.GetInt32(2),
                DateTimeOffset.FromFileTime(r.GetInt64(3)), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6))
            {
                ParentPid = r.GetInt32(7),
                Peak = r.GetInt64(9),
                Handles = (uint)r.GetInt64(10),
                Threads = (uint)r.GetInt64(11),
                CpuTicks = r.GetInt64(12),
                ReadBytes = r.GetInt64(13),
                WriteBytes = r.GetInt64(14),
            };
        }, id);
        return Query("SELECT * FROM snap WHERE id=@p0", r =>
        {
            long V(string name) => (long)r[name];
            var system = new SystemMemory(WindowsMemorySampler.Names, V("total"), V("available"), V("committed"), V("ceiling"),
                [new("nonpaged-pool", "Nonpaged pool", V("nonpaged"), "", true),
                 new("paged-pool", "Paged pool (resident)", V("resident"), "", true),
                 new("file-cache", "File cache", V("cache"), ""), new("driver-code", "Driver code", V("driver"), ""),
                 new("kernel-code", "Kernel code", V("code"), "")],
                [new("modified", "Modified", V("modified"), "")], [new("standby", "Standby", V("standby"), "Available cache")],
                TimeSpan.FromMilliseconds(V("uptime")))
            { PagedTotal = V("paged") };
            return new Frame(id, (string)r["boot"], new MemorySnapshot(DateTimeOffset.FromUnixTimeMilliseconds(V("ms")), system, processes), paths, (string)r["mark"]);
        }, id).Single();
    }

    public Dictionary<string, long?> Totals(long id) => Query("SELECT * FROM snap WHERE id=@p0",
        r => Metrics.ToDictionary(m => m, m => r[m] as long?), id).Single();

    public List<PlotPoint> Plot(long a, long b, string metric, string image)
    {
        string expression = Metrics.Contains(metric) ? metric : metric switch
        {
            "EXE • Private WS" => "coalesce((SELECT sum(pws) FROM instance JOIN reading USING(iid) WHERE image=@p3 COLLATE NOCASE AND sid=s.id),0)",
            "EXE • Private bytes" => "coalesce((SELECT sum(pb) FROM instance JOIN reading USING(iid) WHERE image=@p3 COLLATE NOCASE AND sid=s.id),0)",
            "Instance WS" => "coalesce((SELECT pws FROM reading WHERE iid=@p3 AND sid=s.id),0)",
            "Pool tag" => "CASE WHEN tagState='ok' THEN coalesce((SELECT sum(bytes) FROM tag WHERE name=@p3 AND sid=s.id),0) END",
            _ => throw new ArgumentException("Unknown metric"),
        };
        // One streaming pass, bounded by the chart resolution even at 5 s for months.
        using var c = Command($"SELECT ms,boot,seconds,{expression} FROM snap s WHERE ms BETWEEN @p0 AND @p1 ORDER BY ms", a, b);
        if (expression.Contains("@p3", StringComparison.Ordinal))
        {
            c.Parameters.AddWithValue("@p3", image);
        }
        using var r = c.ExecuteReader();
        var result = new List<PlotPoint>();
        long bucket = -1, prev = 0;
        string? boot = null;
        bool missing = false;
        while (r.Read())
        {
            if (r.IsDBNull(3))
            {
                missing = true;
                continue;
            }
            var t = r.GetInt64(0);
            var v = r.GetInt64(3);
            var next = (t - a) * 900 / Math.Max(1, b - a);
            bool reboot = boot != null && boot != r.GetString(1);
            bool gap = missing || (prev != 0 && t - prev > 1500 * r.GetInt64(2));
            if (next != bucket)
            {
                result.Add(new(t, v, v, v, reboot, gap));
            }
            else
            {
                var old = result[^1];
                result[^1] = new(t, Math.Min(old.Low, v), Math.Max(old.High, v), v, old.Boot || reboot, old.Gap || gap);
            }
            missing = false;
            prev = t;
            bucket = next;
            boot = r.GetString(1);
        }
        return result;
    }

    // Compare four consecutive time windows. Require observations in all four,
    // a stable image count and a single boot. An increase is a lead, not a leak verdict.
    public List<Trend> Trends(long a, long b, long threshold)
    {
        if (b <= a || Number("SELECT count(DISTINCT boot) FROM snap WHERE ms BETWEEN @p0 AND @p1", a, b) != 1)
            throw new InvalidOperationException("Choose a non-empty interval within one Windows boot.");
        return Query("""
            WITH samples AS (
              SELECT image AS item,ms,sum(pb) AS v,count(*) AS n,0 AS sys
              FROM snap JOIN reading ON sid=id JOIN instance USING(iid)
              WHERE ms BETWEEN @p0 AND @p1 GROUP BY sid,image
              UNION ALL SELECT 'nonpaged',ms,nonpaged,1,1 FROM snap WHERE ms BETWEEN @p0 AND @p1
              UNION ALL SELECT 'paged',ms,paged,1,1 FROM snap WHERE ms BETWEEN @p0 AND @p1
              UNION ALL SELECT 'committed',ms,committed,1,1 FROM snap WHERE ms BETWEEN @p0 AND @p1
            ), quarters AS (
              SELECT item,sys,((ms-@p0)*4/(@p1-@p0+1)) AS q,avg(v) AS mean,min(n) AS lo,max(n) AS hi,count(*) AS cnt
              FROM samples GROUP BY item,sys,q
            ), series AS (
              SELECT item,sys,max(CASE WHEN q=0 THEN mean END) AS v0,max(CASE WHEN q=1 THEN mean END) AS v1,
                max(CASE WHEN q=2 THEN mean END) AS v2,max(CASE WHEN q=3 THEN mean END) AS v3,sum(cnt) AS observations
              FROM quarters GROUP BY item,sys HAVING min(cnt)>=2 AND min(lo)=max(hi)
            )
            SELECT * FROM series WHERE v0<v1 AND v1<v2 AND v2<v3 AND v3-v0>=@p2 ORDER BY v3-v0 DESC LIMIT 500
            """, r => new Trend(r.GetString(0), r.GetBoolean(1), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetInt64(6)), a, b, threshold);
    }

    public List<string> Ranking(long a, long b, string sort, bool commit)
    {
        var order = sort switch { "Average" => "avg(v)", "Duration" => "max(ms)-min(ms)", "Count" => "max(n)", _ => "max(v)" };
        return Query($"""
            WITH groups AS (
              SELECT image,ms,sum({(commit ? "pb" : "pws")}) v,count(*) n
              FROM snap JOIN reading ON sid=id JOIN instance USING(iid)
              WHERE ms BETWEEN @p0 AND @p1 GROUP BY sid,image)
            SELECT image,avg(v),max(v),max(n),min(ms),max(ms),count(*) FROM groups
            GROUP BY image ORDER BY {order} DESC LIMIT 1000
            """, r => $"{r.GetString(0),-24}  Max {r.GetDouble(2) / 1048576,9:N1} MiB   Average {r.GetDouble(1) / 1048576,9:N1} MiB   Up to {r.GetInt32(3)} at once   First to last {(r.GetInt64(5) - r.GetInt64(4)) / 3600000d:F2} h   {r.GetInt32(6)} samples", a, b);
    }

    public List<string> Events(long a, long b) => Query("""
        WITH life AS (
          SELECT iid,min(sid) first,max(sid) last FROM snap JOIN reading ON sid=id
          WHERE ms BETWEEN @p0 AND @p1 GROUP BY iid)
        SELECT i.image,i.pid,i.parent,i.start,f.ms,l.ms,i.path,
          (SELECT ms FROM snap WHERE id>last AND boot=i.boot AND ms<=@p1 ORDER BY id LIMIT 1),
          (SELECT p.image FROM instance p JOIN reading pr ON p.iid=pr.iid
            WHERE p.pid=i.parent AND p.boot=i.boot AND p.start>0 AND p.start<=i.start AND pr.sid=first) parentName,
          EXISTS(SELECT 1 FROM instance p JOIN reading pr ON p.iid=pr.iid
            WHERE p.pid=i.parent AND p.boot=i.boot AND p.start>0 AND p.start<=i.start AND pr.sid=last) parentHere
        FROM life JOIN instance i USING(iid) JOIN snap f ON f.id=first JOIN snap l ON l.id=last
        ORDER BY parentName IS NOT NULL AND parentHere=0 DESC,l.ms DESC LIMIT 3000
        """, r =>
        {
            string T(int i) => DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i)).LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var start = r.GetInt64(3) > 0 ? DateTime.FromFileTime(r.GetInt64(3)).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "—";
            var flag = !r.IsDBNull(8) && !r.GetBoolean(9) ? "CHECK" : "     ";
            return $"{flag}  {start}  {T(4)}  {T(5)}  {(r.IsDBNull(7) ? "              " : T(7))}  {r[0]} #{r[1]} ← {r[8]} #{r[2]}   {r[6]}";
        }, a, b);

    public List<PoolEntry> Tags(long id) => Query("SELECT name,pool,allocs,frees,bytes FROM tag WHERE sid=@p0",
        r => new PoolEntry(r.GetString(0), r.GetString(1), (uint)r.GetInt64(2), (uint)r.GetInt64(3), r.GetInt64(4)), id);

    public string Export(string folder, long a, long b)
    {
        var dir = Path.Combine(folder, "Export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        foreach (var (name, query) in new[]
        {
            ("system", "SELECT * FROM snap"),
            ("processes", "SELECT ms,instance.*,sid,pws,ws,pb,peak,reading.handles,reading.threads,cpu,ioRead,ioWrite FROM snap JOIN reading ON sid=id JOIN instance USING(iid)"),
            ("tags", "SELECT ms,tag.*,allocs-frees outstanding,bytes/nullif(allocs-frees,0) perAlloc FROM snap JOIN tag ON sid=id"),
        })
        {
            using var c = Command(query + " WHERE ms BETWEEN @p0 AND @p1 ORDER BY ms", a, b);
            using var r = c.ExecuteReader();
            using var file = new StreamWriter(Path.Combine(dir, name + ".csv"), false, new UTF8Encoding(true));
            file.WriteLine(string.Join(',', Enumerable.Range(0, r.FieldCount).Select(r.GetName)));
            while (r.Read())
            {
                for (int i = 0; i < r.FieldCount; i++)
                {
                    if (i > 0)
                    {
                        file.Write(',');
                    }
                    if (r[i] is string value)
                    {
                        if (value.TrimStart() is [('=' or '+' or '-' or '@'), ..])
                        {
                            value = "'" + value;
                        }
                        file.Write('"' + value.Replace("\"", "\"\"") + '"');
                    }
                    else
                    {
                        file.Write(Convert.ToString(r[i], CultureInfo.InvariantCulture));
                    }
                }
                file.WriteLine();
            }
        }
        return dir;
    }
}
