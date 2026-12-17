using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using MemoryMap.Core;

namespace MemoryMap.App;

internal sealed partial class AuditPanel
{
    private readonly TextBox _search = new() { PlaceholderText = "Find EXE or PID", Width = 155 };
    private readonly ComboBox _filter = Choice("All", "Running", "Closed", "Growth", "Selected"), _scope = Choice("EXE", "Process");
    private readonly WrapPanel _legend = Row(), _tools = Row();
    private readonly StackPanel _info = new(), _table = new();
    private readonly TextBlock _live = Label(""), _composition = Label("");
    private readonly List<Target> _checked = [];
    private readonly ListBox _activity = new();
    private ActivityReport? _report;
    private Target? _focus;
    private int _order = 3;
    private bool _descending = true, _binding;
    private bool Active => _mode.SelectedIndex == 0;
    private bool Narrow => Bounds.Width < 740;
    private static string M(double bytes) => $"{bytes / 1048576:N1}";
    private static string D(long bytes) => $"{bytes / 1048576d:+0.0;-0.0;0.0}";
    private static string At(long ms) => Date(ms)[5..19];

    private readonly Button _allApps = new() { Content = "All apps", IsVisible = false };
    private string? _drillName;
    private void AllApps()
    {
        _focus = null;
        _drillName = null;
        _scope.SelectedIndex = _filter.SelectedIndex = 0;
        _search.Text = "";
        BindActivity();
    }

    private void SetupActivity()
    {
        _tools.Children.Add(_scope);
        _tools.Children.Add(_search);
        _tools.Children.Add(_filter);
        _tools.Children.Add(_allApps);
        _allApps.Click += (_, _) => AllApps();
        _scope.SelectionChanged += (_, _) => BindActivity();
        _filter.SelectionChanged += (_, _) => BindActivity();
        _search.TextChanged += (_, _) => BindActivity();
        _activity.SelectionChanged += (_, _) =>
        {
            if (_binding)
                return;
            _focus = (_activity.SelectedItem as ActivityRow)?.Key;
            Detail(_activity.SelectedItem as ActivityRow);
        };
        bool narrow = Narrow;
        SizeChanged += (_, _) => { if (narrow != Narrow) { narrow = Narrow; BindActivity(); } };
        _composition.TextWrapping = TextWrapping.Wrap;
        _tip.FontSize = 12;
        _activity.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
    }

    private Grid ActivityLine(ActivityRow? r)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Narrow ? "30,*,65,90,78" : "32,*,72,72,92,85,80,84") };
        void Cell(Control c, int i)
        { Grid.SetColumn(c, i); grid.Children.Add(c); }
        if (r != null)
        {
            var check = new CheckBox { IsChecked = _checked.Contains(r.Key), MinWidth = 0, Width = 30 };
            ToolTip.SetTip(check, "Show private RAM on graph");
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true)
                {
                    if (_checked.Count == AuditChart.Colors.Length)
                    {
                        check.IsChecked = false;
                        _error.Text = "Select up to six lines. Clear a line to add another.";
                        _error.IsVisible = true;
                        return;
                    }
                    if (!_checked.Contains(r.Key))
                        _checked.Add(r.Key);
                }
                else
                { _checked.Remove(r.Key); }
                Reload();
            };
            Cell(check, 0);
        }
        string[] titles = ["Name", "Start", "End", "Maximum", "Average", "Change", "At end"];
        string[] values = r == null ? titles : [r.Key.Title,
            M(r.Initial),M(r.End),M(r.Peak),M(r.Average),D(r.Delta), r.Closed ? "Closed" : r.Key.Id==0 ? $"{r.AtEnd} active" : "Running"];
        int col = 1;
        foreach (int i in Narrow ? new[] { 0, 2, 3, 5 } : new[] { 0, 1, 2, 3, 4, 5, 6 })
        {
            if (r == null)
            {
                var b = new Button
                {
                    Content = titles[i] + (i == _order ? _descending ? " ↓" : " ↑" : ""),
                    FontSize = 13,
                    Padding = new Thickness(3),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right
                };
                b.Click += (_, _) => { _descending = i != _order || !_descending; _order = i; BindActivity(); };
                ToolTip.SetTip(b, i == 4 ? "Average while present" : $"Sort by {titles[i]}");
                Cell(b, col++);
            }
            else
            {
                var label = Label(values[i]);
                label.HorizontalAlignment = i == 0 ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
                label.Margin = new Thickness(3, 0);
                if (i == 0 && Narrow && r.Closed)
                    label.Text = "Closed · " + values[i];
                if (i == 0)
                    ToolTip.SetTip(label, r.Key.Title);
                Cell(label, col++);
            }
        }
        return grid;
    }

    private void BindActivity()
    {
        if (!Active || _report == null)
            return;
        var q = _search.Text?.Trim() ?? "";
        bool pid = int.TryParse(q, out _);
        if (_scope.SelectedIndex != 1 || q != _drillName)
            _drillName = null;
        _allApps.IsVisible = q.Length > 0 || _scope.SelectedIndex != 0 || _filter.SelectedIndex != 0;
        var rows = _report.Rows.Where(r => (_filter.SelectedIndex == 4 ? _checked.Contains(r.Key) :
            (r.Key.Id != 0) == (_scope.SelectedIndex == 1 || pid)) &&
            ((_drillName != null ? r.Key.Name.Equals(q, StringComparison.OrdinalIgnoreCase) : r.Key.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) || (pid && r.Key.Pid.ToString() == q)) &&
            (_filter.SelectedIndex switch { 1 => !r.Closed, 2 => r.Closed, 3 => r.Delta > 0, _ => true }));
        IComparable Value(ActivityRow r) => _order switch
        {
            0 => r.Key.Title,
            1 => r.Initial,
            2 => r.End,
            3 => r.Peak,
            4 => r.Average,
            5 => r.Delta,
            _ => r.Closed ? 0 : Math.Max(1, r.AtEnd)
        };
        var list = (_descending ? rows.OrderByDescending(Value) : rows.OrderBy(Value)).ThenBy(r => r.Key.Title).ToList();
        _table.Children.Clear();
        var header = ActivityLine(null);
        header.Margin = new Thickness(12, 0, 12, 0);
        _table.Children.Add(header);
        _binding = true;
        _activity.ItemTemplate = new FuncDataTemplate<ActivityRow>((row, _) => ActivityLine(row));
        _activity.ItemsSource = list;
        _activity.SelectedItem = list.Find(r => r.Key == _focus);
        _binding = false;
        Detail(_activity.SelectedItem as ActivityRow);
        _header.Text = list.Count == 0 ? "No matching processes. Try All or clear the search." :
            $"Private RAM (MiB)  ·  {list.Count} {(list.Count == 1 ? "row" : "rows")}  ·  Average while present · Click for details or tick to plot";
        _header.IsVisible = true;
    }

    private void Detail(ActivityRow? r)
    {
        _info.Children.Clear();
        if (r == null || _report == null)
            return;
        var f = _report.Frames;
        void Note(string s)
        {
            var t = Label(s);
            t.TextWrapping = TextWrapping.Wrap;
            _info.Children.Add(t);
        }
        var close = new Button { Content = "Close details" };
        close.Click += (_, _) => _activity.SelectedItem = null;
        var title = Label($"{r.Key.Title}   ·   {(r.Closed ? "Closed" : "Running at end")}   ·   Last {M(r.Last)} MiB   ·   Maximum {M(r.Peak)} MiB");
        title.FontWeight = FontWeight.SemiBold;
        var actions = Row(title, close);
        if (r.Key.Id == 0)
        {
            var drill = new Button { Content = $"View processes ({r.Instances})" };
            drill.Click += (_, _) => { _filter.SelectedIndex = 0; _search.Text = r.Key.Name; _scope.SelectedIndex = 1; _drillName = r.Key.Name; BindActivity(); };
            actions.Children.Add(drill);
            actions.Children.Add(Label($"{r.AtEnd} at end · {r.Concurrent} most at once · {r.Instances} distinct processes in period"));
        }
        _info.Children.Add(actions);
        Note($"Seen {At(f[r.First].Ms)} → {At(f[r.Final].Ms)}   ·   Start {M(r.Initial)}   End {M(r.End)}   Average while present {M(r.Average)}   Increases {M(r.Up)}   Decreases {M(r.Down)} MiB (sample changes)");
        int before = r.First - 1, after = r.Final + 1;
        bool left = _report.Continuous(r.First), right = _report.Continuous(after);
        var stages = new List<(string Title, int I, long Own)>();
        if (left)
            stages.Add(("Before", before, 0));
        stages.Add(("Maximum", r.Highest, r.Peak));
        stages.Add(("Last", r.Final, r.Last));
        if (right)
            stages.Add(("Absent", after, 0));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1.2*," + string.Join(",", stages.Select(_ => "*"))) };
        void Cell(int x, int y, string text)
        {
            if (grid.RowDefinitions.Count <= y)
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var cell = Label(text);
            cell.FontSize = 12;
            cell.HorizontalAlignment = x == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            Grid.SetColumn(cell, x);
            Grid.SetRow(cell, y);
            grid.Children.Add(cell);
        }
        string[] names = ["MiB", "Time", "RAM used", "Other private", "Kernel pools", "File cache"];
        for (int j = 0; j < names.Length; j++)
            Cell(0, j, names[j]);
        int col = 0;
        foreach (var (name, i, own) in stages)
        {
            var frame = f[i];
            Cell(++col, 0, name);
            Cell(col, 1, Date(frame.Ms)[11..19]);
            Cell(col, 2, M(frame.Used));
            Cell(col, 3, M(frame.Private - own));
            Cell(col, 4, M(frame.Pool));
            Cell(col, 5, M(frame.Cache));
        }
        _info.Children.Add(grid);
        var continuous = left && right && Enumerable.Range(r.First, after - r.First + 1).All(_report.Continuous);
        Note((right ? $"Absent by {At(f[after].Ms)} · RAM vs last {D(f[after].Used - f[r.Final].Used)} MiB. " :
            r.Closed ? "Gap or reboot after last reading. " : "Still present at end. ") +
            (continuous ? $"RAM vs before {D(f[after].Used - f[before].Used)} MiB. " : "No continuous before/after comparison. ") +
            "System changes include other activity.");
    }
}
