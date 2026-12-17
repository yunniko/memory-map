using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MemoryMap.App;

internal sealed class AuditChart : Control
{
    internal record Line(string Name, List<PlotPoint> Data, Target? Key = null);
    internal static readonly string[] Colors = ["#63C8FF", "#FFBC62", "#6AE6AB", "#E29AFF", "#FF818E", "#EBE77D"];
    private List<Line> _lines = [];
    private long _start, _end, _saved;
    private (long Start, long End)? _zoom;
    private double? _press;
    private bool _counts;
    private double WidthX => Math.Max(1, Bounds.Width - 114);
    private long Left => _zoom?.Start ?? _start;
    private long Right => _zoom?.End ?? _end;
    private double X(long ms) => 78 + WidthX * (ms - Left) / Math.Max(1d, Right - Left);
    private long Time(double x) => Left + (long)(Math.Clamp((x - 78) / WidthX, 0, 1) * (Right - Left));
    public Action<long>? Pick { get; set; }
    private Point? _mouse;
    public long? CursorTime { get; set; }
    public long Latest => _end;
    public void Reset() { _zoom = null; InvalidateVisual(); }
    public AuditChart()
    {
        Height = 158;
        ClipToBounds = true;
        var click = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        long pending = 0;
        click.Tick += (_, _) => { click.Stop(); Pick?.Invoke(pending); };
        DetachedFromVisualTree += (_, _) => click.Stop();
        PointerPressed += (_, e) =>
        {
            click.Stop();
            if (e.ClickCount == 2)
            { _press = null; Reset(); return; }
            _press = e.GetPosition(this).X;
            e.Pointer.Capture(this);
        };
        PointerReleased += (_, e) =>
        {
            var x = e.GetPosition(this).X;
            if (_press is double from && Math.Abs(from - x) > 8 && Time(from) != Time(x))
            { _zoom = (Time(Math.Min(from, x)), Time(Math.Max(from, x))); }
            else if (_press != null && x >= 78 && x <= 78 + WidthX && _start > 0)
            { pending = Time(x); click.Start(); }
            _press = null;
            e.Pointer.Capture(null);
            InvalidateVisual();
        };
        PointerMoved += (_, e) => { _mouse = e.GetPosition(this); InvalidateVisual(); };
        PointerExited += (_, _) => { _mouse = null; InvalidateVisual(); };
    }

    private string Clock(long t) => DateTimeOffset.FromUnixTimeMilliseconds(t).LocalDateTime.ToString(
        Right - Left >= 86400000 ? "MM-dd HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);
    private string Value(long v) => _counts ? $"{v:N0}" : $"{v / 1048576d:N1} MiB";
    public void Show(List<Line> lines, long start, long end, bool counts)
    {
        if (_zoom is { } z && (z.End < start || z.Start > end))
            Reset();
        _lines = lines;
        _start = start;
        _end = _saved = end;
        _counts = counts;
        InvalidateVisual();
    }

    public void Append(long ms, Func<Line, long?> read)
    {
        if (ms <= _end)
            return;
        bool gap = ms - _end > 3500;
        foreach (var line in _lines)
        {
            if (read(line) is not long value)
                continue;
            if (line.Data.Count >= 1800 && line.Data.FindIndex(p => p.Ms > _saved) is int index && index >= 0)
                line.Data.RemoveAt(index);
            line.Data.Add(new(ms, value, value, value, false, gap));
            _end = ms;
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext dc)
    {
        dc.FillRectangle(Brush.Parse("#101C2C"), new Rect(Bounds.Size), 5);
        var points = _lines.SelectMany(l => l.Data).Where(p => p.Ms >= Left && p.Ms <= Right).ToArray();
        void Text(string s, double x, double y, double anchor = 0)
        {
            var label = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Typeface.Default, 11, Brushes.LightGray);
            dc.DrawText(label, new Point(x - label.Width * anchor, y));
        }
        if (points.Length == 0)
        { Text("No readings here · double-click to reset", 78, 70); return; }
        var lo = points.Min(p => p.Low);
        var hi = points.Max(p => p.High);
        if (hi == lo)
        { lo = 0; hi = Math.Max(hi, _counts ? 4 : 1048576); }
        double Y(long v) => 128 - 113d * (v - lo) / (hi - lo);
        var grid = new Pen(Brush.Parse("#30435B"));
        for (int i = 0; i <= 4; i++)
        {
            var v = lo + (hi - lo) * i / 4;
            if (i > 0 && v == lo)
                continue;
            Text(Value(v), 71, Y(v) - 7, 1);
            dc.DrawLine(grid, new(78, Y(v)), new(78 + WidthX, Y(v)));
        }
        var ticks = Math.Max(1, (int)(WidthX / 110));
        for (int i = 0; i <= ticks; i++)
        {
            var t = Left + (Right - Left) * i / ticks;
            Text(Clock(t), X(t), 135, i == ticks ? 0.65 : 0.5);
            if (Left == Right)
                break;
        }
        for (int i = 0; i < _lines.Count; i++)
        {
            var color = Brush.Parse(Colors[i]);
            var pen = new Pen(color, 1.7);
            Point? prev = null;
            foreach (var p in _lines[i].Data)
            {
                if (p.Ms < Left || p.Ms > Right)
                    continue;
                var x = X(p.Ms);
                var point = new Point(x, Y(p.Last));
                if (p.Boot || p.Gap)
                    dc.DrawLine(new Pen(p.Boot ? Brushes.Orange : Brushes.SlateGray), new(x, 10), new(x, 130));
                else if (prev is { } start)
                    dc.DrawLine(pen, start, point);
                if (p.Low != p.High)
                    dc.DrawLine(pen, new(x, Y(p.Low)), new(x, Y(p.High)));
                if (points.Length < 160 || prev == null || p.Boot || p.Gap || p.Ms == Right)
                    dc.DrawEllipse(color, null, point, 2.4, 2.4);
                prev = point;
            }
        }
        if (CursorTime is long cursor && cursor >= Left && cursor <= Right)
            dc.DrawLine(new Pen(Brushes.Gold, 2), new(X(cursor), 8), new(X(cursor), 130));
        if (_mouse is not { } mouse || mouse.X < 78 || mouse.X > 78 + WidthX)
            return;
        var nearest = points.MinBy(p => Math.Abs(p.Ms - Time(mouse.X)))!;
        var at = X(nearest.Ms);
        dc.DrawLine(new Pen(Brushes.White), new(at, 8), new(at, 130));
        FormattedText Caption(string text, IBrush brush) => new(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, 12, brush);
        var rows = new List<(FormattedText Name, FormattedText Value)>();
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var color = Brush.Parse(Colors[i]);
            var p = line.Data.FirstOrDefault(v => v.Ms == nearest.Ms);
            if (p != null)
                dc.DrawEllipse(color, new Pen(Brushes.White), new(at, Y(p.Last)), 3.5, 3.5);
            var name = line.Name.Length > 28 ? line.Name[..18] + "…" + line.Name[^8..] : line.Name;
            rows.Add((Caption(name, color), Caption(p == null ? "—" : Value(p.Last), color)));
        }
        var time = Caption(DateTimeOffset.FromUnixTimeMilliseconds(nearest.Ms).LocalDateTime.ToString("MM-dd HH:mm:ss")
            + (nearest.Boot ? "  ·  restart" : nearest.Gap ? "  ·  after gap" : ""), Brushes.White);
        double width = Math.Max(time.Width + 20, rows.Max(r => r.Name.Width) + rows.Max(r => r.Value.Width) + 34);
        double left = at + width + 12 < Bounds.Width ? at + 12 : Math.Max(0, at - width - 12);
        double height = 30 + rows.Count * 18;
        double top = Math.Clamp(mouse.Y - height / 2, 3, Bounds.Height - height - 3);
        dc.DrawRectangle(Brush.Parse("#071221"), new Pen(Brushes.SlateGray), new Rect(left, top, width, height), 5, 5);
        dc.DrawText(time, new(left + 10, top + 5));
        foreach (var row in rows)
        {
            top += 18;
            dc.DrawText(row.Name, new(left + 10, top + 7));
            dc.DrawText(row.Value, new(left + width - row.Value.Width - 10, top + 7));
        }
    }
}
