using MemoryMap.Core;
using MemoryMap.Windows;

namespace MemoryMap.App;

internal static class AuditAnalysis
{
    internal static List<Change> Compare(Frame a, Frame b, string group, string measure)
    {
        Dictionary<string, (long Value, int Count, string Detail)> Collect(Frame f)
        {
            var processes = f.Sample.Processes.ToDictionary(p => p.Pid);
            string Identity(ProcessSample p) => $"{p.ImageName} #{p.Pid} {p.StartTime:yyyy-MM-dd HH:mm:ss.fff} [{f.Boot}/{p.StartTime.ToFileTime()}]";
            string Tree(ProcessSample p)
            {
                var chain = new List<string> { p.ImageName };
                while (processes.TryGetValue(p.ParentPid, out var parent) && parent.StartTime < p.StartTime && parent.StartTime.ToFileTime() > 0)
                {
                    p = parent;
                    chain.Add(p.ImageName);
                }
                chain.Reverse();
                return string.Join(" › ", chain);
            }
            string Key(ProcessSample p) => group switch
            {
                "Process" => Identity(p),
                "Path" => f.Paths[p.Pid] is { Length: > 0 } path ? path : "? " + p.ImageName,
                "Parent tree" => Tree(p),
                "Category" => p.Kind.ToString(),
                _ => p.ImageName,
            };
            long Value(ProcessSample p) => measure switch
            {
                "Private bytes" => p.PrivateCommit,
                "Working set" => p.WorkingSet,
                "Handles" => p.Handles,
                "Threads" => p.Threads,
                _ => p.PrivateWorkingSet,
            };
            return processes.Values.GroupBy(Key).ToDictionary(g => g.Key, g =>
                (g.Sum(Value), g.Count(), group == "Process" ? $"PPID {g.First().ParentPid}  {f.Paths[g.First().Pid]}" : ""));
        }
        var x = Collect(a);
        var y = Collect(b);
        return x.Keys.Union(y.Keys).Select(k =>
        {
            var before = x.GetValueOrDefault(k);
            var after = y.GetValueOrDefault(k);
            return new Change(k, before.Value, after.Value, before.Count, after.Count, after.Detail ?? before.Detail);
        }).ToList();
    }

    internal static List<Change> CompareTags(List<PoolEntry> a, List<PoolEntry> b)
    {
        var x = a.ToDictionary(t => t.Tag + " / " + t.Pool);
        var y = b.ToDictionary(t => t.Tag + " / " + t.Pool);
        return x.Keys.Union(y.Keys).Select(k =>
        {
            var first = x.GetValueOrDefault(k);
            var last = y.GetValueOrDefault(k);
            var diff = (long)(last?.Allocs ?? 0) - (last?.Frees ?? 0);
            return new Change(k, first?.Bytes ?? 0, last?.Bytes ?? 0, first == null ? 0 : 1, last == null ? 0 : 1,
                last == null ? "" : $"alloc {last.Allocs}   free {last.Frees}   diff {diff}   B/alloc {(diff > 0 ? (last.Bytes / diff).ToString() : "—")}");
        }).ToList();
    }

    internal static MapNode Difference(IEnumerable<Change> changes)
    {
        var groups = changes.Where(c => c.Delta != 0).GroupBy(c => c.Delta > 0).Select(g =>
        {
            var type = g.Key ? MemoryGroup.Kernel : MemoryGroup.Available;
            var tiles = g.Select(c => new MapNode(c.Name, (g.Key ? "+ " : "− ") + c.Name, NodeKind.Figure, type,
                Math.Abs(c.Delta), [])).OrderByDescending(n => n.Bytes).ToList();
            return new MapNode(g.Key ? "up" : "down", g.Key ? "Growth +" : "Released −", NodeKind.Group, type, tiles.Sum(t => t.Bytes), tiles);
        }).ToList();
        return new("difference", "Absolute change", NodeKind.Root, MemoryGroup.Apps, groups.Sum(g => g.Bytes), groups);
    }
}
