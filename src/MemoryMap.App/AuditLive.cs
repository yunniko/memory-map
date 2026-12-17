using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MemoryMap.Core;

namespace MemoryMap.App;

internal sealed partial class AuditPanel
{
    private readonly Queue<(long Ms, long?[] Values)> _tail = new();
    private string _shownMetric = "", _shownImage = "";
    private List<AuditChart.Line> _lines = [];
    private long _savedAt;

    private void DisplayChart(List<AuditChart.Line> lines, long a, long b, string metric, string image)
    {
        if (_shownMetric != metric || _shownImage != image || !_lines.Select(l => l.Key).SequenceEqual(lines.Select(l => l.Key)))
            _tail.Clear();
        _shownMetric = metric;
        _shownImage = image;
        _lines = lines;
        _savedAt = b;
        _chart.Show(lines, a, b, (metric is "handles" or "threads" or "processes") && lines[0].Key == null);
        _legend.Children.Clear();
        for (int i = 0; i < lines.Count; i++)
        {
            var label = Label("● " + lines[i].Name);
            label.Foreground = Brush.Parse(AuditChart.Colors[i]);
            _legend.Children.Add(new Border { Background = Brush.Parse("#101C2C"), Padding = new Thickness(6, 2), Child = label });
        }
        if (lines[0].Key != null)
        {
            var clear = new Button { Content = "Clear lines" };
            clear.Click += (_, _) => { _checked.Clear(); Reload(); };
            _legend.Children.Add(clear);
        }
        _legend.Children.Add(_live);
        while (_tail.TryPeek(out var head) && head.Ms <= b)
            _tail.Dequeue();
        if (_recorder.Running && _range.SelectedIndex != 6)
        {
            foreach (var sample in _tail)
                _chart.Append(sample.Ms, line => sample.Values[_lines.IndexOf(line)]);
        }

        UpdateLive();
    }

    private void UpdateLive()
    {
        if (_lines.Count == 0)
            return;
        bool live = _recorder.Running && _range.SelectedIndex != 6;
        if (live && DataContext is MainViewModel { Breakdown.Snapshot: var s } && s.Taken.ToUnixTimeMilliseconds() > _chart.Latest)
        {
            var sys = s.System;
            long? Read(AuditChart.Line line)
            {
                if (line.Key is { } k)
                {
                    return s.Processes.Where(p => k.Id == 0 ? p.ImageName.Equals(k.Name, StringComparison.OrdinalIgnoreCase) :
                        p.Pid == k.Pid && p.StartTime.ToFileTime() == k.Start).Sum(p => p.PrivateWorkingSet);
                }
                return _shownMetric switch
                {
                    "used" => sys.Used,
                    "available" => sys.Available,
                    "committed" => sys.CommitTotal,
                    "total" => sys.TotalPhysical,
                    "ceiling" => sys.CommitLimit,
                    "paged" => sys.PagedTotal,
                    "processes" => s.Processes.Count,
                    "privateWS" => s.Processes.Sum(p => p.PrivateWorkingSet),
                    "privateBytes" => s.Processes.Sum(p => p.PrivateCommit),
                    "handles" => s.Processes.Sum(p => (long)p.Handles),
                    "threads" => s.Processes.Sum(p => (long)p.Threads),
                    "EXE • Private WS" or "EXE • Private bytes" => s.Processes.Where(p => p.ImageName.Equals(_shownImage, StringComparison.OrdinalIgnoreCase))
                        .Sum(p => _shownMetric == "EXE • Private WS" ? p.PrivateWorkingSet : p.PrivateCommit),
                    _ => sys.Kernel.Concat(sys.AvailableNamed).Concat(sys.InUseNamed).FirstOrDefault(f => f.Id == (_shownMetric switch
                    {
                        "resident" => "paged-pool",
                        "nonpaged" => "nonpaged-pool",
                        "cache" => "file-cache",
                        "driver" => "driver-code",
                        "code" => "kernel-code",
                        _ => _shownMetric
                    }))?.Bytes
                };
            }
            var values = _lines.Select(Read).ToArray();
            var ms = s.Taken.ToUnixTimeMilliseconds();
            if (values.Any(v => v != null))
            {
                _tail.Enqueue((ms, values));
                while (_tail.Count > 900)
                    _tail.Dequeue();
                _chart.Append(ms, line => values[_lines.IndexOf(line)]);
            }
        }
        _live.Text = live && _chart.Latest > _savedAt ? $"Live {Date(_chart.Latest)[11..19]}   " +
            string.Join("  /  ", _lines.Select(l => l.Data.LastOrDefault() is { } p ? l.Key == null ? Unit(p.Last) : M(p.Last) + " MiB" : "—")) : "";
    }
}
