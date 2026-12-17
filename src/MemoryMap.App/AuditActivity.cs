using System.Runtime.Versioning;

namespace MemoryMap.App;

internal record RamFrame(long Ms, string Boot, long Interval, long Used, long Private, long Pool, long Cache);
internal record Target(string Name, long Id = 0, int Pid = 0, long Start = 0, string Boot = "")
{
    public string Title => Id == 0 ? Name : $"{Name}  #{Pid}";
}

internal sealed class ActivityRow(Target key)
{
    public Target Key => key;
    public long Initial, End, Last, Peak, Up, Down, Sum;
    public int First = -1, Final = -1, Highest, Count, Instances, AtEnd, Concurrent;
    public bool Closed;
    public long Delta => End - Initial;
    public double Average => Sum / (double)Count;

    public void Observe(int i, long bytes, bool continuous)
    {
        if (First < 0)
            First = i;
        if (i == 0)
            Initial = bytes;
        if (Count == 0 || bytes > Peak)
        { Peak = bytes; Highest = i; }
        if (continuous)
        {
            long change = bytes - (Final == i - 1 ? Last : 0);
            Up += Math.Max(0, change);
            Down += Math.Max(0, -change);
        }
        Final = i;
        Last = bytes;
        Sum += bytes;
        Count++;
    }
}

internal record ActivityReport(List<RamFrame> Frames, List<ActivityRow> Rows)
{
    public bool Continuous(int i) => i > 0 && i < Frames.Count && Frames[i].Boot == Frames[i - 1].Boot
        && Frames[i].Ms - Frames[i - 1].Ms <= Frames[i].Interval * 1500;
}

[SupportedOSPlatform("windows")]
internal sealed partial class AuditStore
{
    public ActivityReport Activity(long a, long b)
    {
        var frames = Query("""
            SELECT ms,boot,seconds,used,privateWS,ifnull(resident,0)+ifnull(nonpaged,0),ifnull(cache,0)
            FROM snap WHERE ms BETWEEN @p0 AND @p1 ORDER BY ms
            """, r => new RamFrame(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
                r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)), a, b);
        var report = new ActivityReport(frames, []);
        var groups = new Dictionary<string, ActivityRow>(StringComparer.OrdinalIgnoreCase);
        var tasks = new Dictionary<long, (ActivityRow Task, ActivityRow Group)>();
        var totals = new Dictionary<ActivityRow, (long Bytes, int N)>();
        var previous = new HashSet<ActivityRow>();
        int index = -1;
        void Flush()
        {
            if (report.Continuous(index))
            {
                foreach (var old in previous)
                {
                    if (!totals.ContainsKey(old))
                        old.Down += old.Last;
                }
            }
            previous.Clear();
            previous.UnionWith(totals.Keys);
            foreach (var (group, value) in totals)
            {
                group.Observe(index, value.Bytes, report.Continuous(index));
                group.AtEnd = value.N;
                group.Concurrent = Math.Max(group.Concurrent, value.N);
            }
            totals.Clear();
        }
        using var c = Command("""
            SELECT s.ms,r.iid,r.pws,i.image,i.pid,i.start FROM snap s
            CROSS JOIN reading r ON r.sid=s.id JOIN instance i ON i.iid=r.iid
            WHERE s.ms BETWEEN @p0 AND @p1 ORDER BY s.ms
            """, a, b);
        using var reader = c.ExecuteReader();
        while (reader.Read())
        {
            var ms = reader.GetInt64(0);
            if (index < 0 || ms != frames[index].Ms)
            {
                Flush();
                do
                { index++; if (frames[index].Ms != ms) Flush(); } while (frames[index].Ms != ms);
            }
            long id = reader.GetInt64(1), bytes = reader.GetInt64(2);
            if (!tasks.TryGetValue(id, out var item))
            {
                var name = reader.GetString(3);
                if (!groups.TryGetValue(name, out var group))
                    groups[name] = group = new(new Target(name));
                group.Instances++;
                tasks[id] = item = (new(new Target(name, id, reader.GetInt32(4), reader.GetInt64(5), frames[index].Boot)), group);
            }
            item.Task.Observe(index, bytes, report.Continuous(index));
            var total = totals.GetValueOrDefault(item.Group);
            totals[item.Group] = (total.Bytes + bytes, total.N + 1);
        }
        Flush();
        report.Rows.AddRange(groups.Values);
        report.Rows.AddRange(tasks.Values.Select(x => x.Task));
        foreach (var row in report.Rows)
        {
            row.Closed = row.Final < frames.Count - 1;
            if (!row.Closed)
                row.End = row.Last;
            else
                row.AtEnd = 0;
            // Each disappearance contributes a fall to zero, including gaps between EXE runs.
            if ((row.Key.Id != 0 || row.Final == index) && report.Continuous(row.Final + 1))
                row.Down += row.Last;
        }
        return report;
    }
}
