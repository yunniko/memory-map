using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MemoryMap.Core;

namespace MemoryMap.App;

[SupportedOSPlatform("windows")]
internal sealed partial class AuditPanel : UserControl
{
    private readonly AuditRecorder _recorder;
    private readonly TextBox _a = Box(187), _b = Box(187), _image = Box(150), _days = Box(62), _limit = Box(80);
    private readonly TextBox _threshold = new() { Text = "32", Width = 62 };
    private readonly ComboBox _marks = new() { Width = 260 };
    private readonly ComboBox _metric = Choice([.. AuditStore.Metrics, "EXE • Private WS", "EXE • Private bytes", "Pool tag"]);
    private readonly ComboBox _group = Choice("EXE", "Process", "Path", "Parent tree", "Category", "Pool tags");
    private readonly ComboBox _measure = Choice("Private WS", "Private bytes", "Working set", "Handles", "Threads");
    private readonly ComboBox _sort = Choice("Δ magnitude", "Growth", "Released", "Current", "Relative", "Count");
    private readonly ComboBox _memory, _ranking;
    private readonly ComboBox _rank = Choice("Peak", "Average", "Duration", "Count");
    private readonly ComboBox _seconds = Choice("5", "15", "30", "60", "300", "900");
    private readonly CheckBox _tags = new() { Content = "Pool tags • 5 min" };
    private readonly TextBlock _status = Label(""), _tip = Label(""), _summary = Label(""), _error = Label(""), _mapTip = Label("");
    private readonly AuditChart _chart = new();
    private readonly TreemapControl _map = new();
    private readonly ListBox _rows = new() { FontFamily = new FontFamily("Consolas"), FontSize = 13 };
    private readonly TextBlock _header = Label("");
    private readonly DispatcherTimer _play = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Button _playButton = new() { Content = "Play" };
    private readonly DockPanel _body = new();
    private MapNode? _root;
    private bool _busy;
    private readonly ComboBox _mode = Choice("Process activity", "Change map", "Snapshot map", "System", "Ranking", "Lifetime", "Trends", "Compare endpoints");
    private readonly ComboBox _range = Choice("Last 24 hours", "Last 10 min", "Last 30 min", "Last hour", "Last 7 days", "All history", "Custom");
    private readonly Button _toggle = new() { MinWidth = 72, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly Button _plotButton;
    private readonly Button _back = new() { Content = "Back to full map", IsVisible = false };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _revision = -1;
    private bool _ready, _manual, _queued;
    private readonly SemaphoreSlim _serial = new(1);
    private const string Format = "yyyy-MM-dd HH:mm:ss.fff";

    private static TextBox Box(double width) => new() { Width = width };
    private static string Caption(string? key) => key switch
    {
        "Process activity" => "Process memory",
        "EXE" => "By app",
        "Process" => "By process",
        "Snapshot map" => "RAM at a moment",
        "Ranking" => "Top apps",
        "Lifetime" => "Process history",
        "Trends" => "Steady growth",
        "Compare endpoints" => "Start vs end",
        "System" => "System changes",
        "Change map" => "Map of changes",
        "Peak" => "Maximum",
        "Count" => "Process count",
        "Duration" => "First to last seen",
        "Δ magnitude" => "Largest change",
        "Private WS" or "privateWS" => "Private RAM",
        "Private bytes" or "privateBytes" => "Private commit",
        "Working set" => "RAM incl. shared",
        "EXE • Private WS" => "App private RAM",
        "EXE • Private bytes" => "App private commit",
        "used" => "RAM used",
        "ceiling" => "Commit limit",
        "resident" => "Paged pool in RAM",
        "nonpaged" => "Nonpaged pool",
        "paged" => "Paged pool",
        "total" => "Total RAM",
        "cache" => "File cache",
        "code" => "Kernel code",
        "driver" => "Driver code",
        _ => key ?? ""
    };
    private static ComboBox Choice(params string[] values)
    {
        var template = new Avalonia.Controls.Templates.FuncDataTemplate<string>((v, _) => Label(Caption(v)));
        return new() { ItemsSource = values, ItemTemplate = template, SelectionBoxItemTemplate = template, SelectedIndex = 0, MinWidth = 80 };
    }
    private readonly TextBlock _moment = Label("");
    private readonly Button _prev = new() { Content = "Previous" }, _next = new() { Content = "Next" }, _latest = new() { Content = "Latest" };
    private long? _cursor;
    private long _firstMs, _lastMs;
    private int _returnMode;
    private static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel { ItemSpacing = 7, LineSpacing = 5, Margin = new Thickness(0, 0, 0, 7) };
        foreach (var c in controls)
        {
            row.Children.Add(c);
        }
        return row;
    }

    private Button ActionButton(string text, Func<Task> action)
    {
        var button = new Button { Content = text };
        button.Click += async (_, _) => await Guard(action);
        return button;
    }

    private async Task Guard(Func<Task> action)
    {
        await _serial.WaitAsync();
        _busy = true;
        _error.IsVisible = true;
        try
        {
            _error.Text = "Reading…";
            await action();
            if (_error.Text == "Reading…")
            {
                _error.Text = "";
            }
        }
        catch (Exception ex)
        {
            Stop();
            _body.Children.Clear();
            _error.Text = ex.Message;
        }
        finally
        {
            _error.IsVisible = !string.IsNullOrEmpty(_error.Text);
            _busy = false;
            _serial.Release();
            if (_clock.IsEnabled && _recorder.Revision != _revision)
            {
                Tick();
            }
        }
    }

    public AuditPanel(AuditRecorder recorder)
    {
        _recorder = recorder;
        _status.FontWeight = FontWeight.SemiBold;
        _error.TextWrapping = _header.TextWrapping = TextWrapping.Wrap;
        _error.Foreground = Brushes.DarkOrange;
        _back.Click += (_, _) => { _map.Root = _root; _back.IsVisible = false; };
        _toggle.Click += async (_, _) =>
        {
            _toggle.IsEnabled = false;
            try
            {
                if (recorder.Running)
                    await Task.Run(recorder.Stop);
                else
                    recorder.Start();
                Tick();
            }
            finally { _toggle.IsEnabled = true; }
        };
        _summary.FontWeight = FontWeight.SemiBold;
        _summary.FontSize = 16;
        _image.PlaceholderText = "Exact EXE / tag";

        _map.NodeClicked += (_, n) =>
        {
            if (n.Children.Count > 0)
            {
                _map.Root = n;
                _back.IsVisible = true;
            }
        };
        _map.PropertyChanged += (_, e) =>
        {
            if (e.Property == TreemapControl.HoveredNodeProperty && _map.HoveredNode is { } n)
            {
                _mapTip.Text = $"{n.Name}   •   {n.Bytes / 1048576d:N2} MiB   {n.Note}";
            }
        };
        SetupActivity();
        _chart.Pick = ms =>
        {
            Stop();
            if (_mode.SelectedIndex != 2)
                _returnMode = _mode.SelectedIndex;
            _cursor = ms;
            _manual = true;
            _mode.SelectedIndex = 2;
            _manual = false;
            Reload();
        };
        _prev.Click += async (_, _) => { Stop(); await Guard(() => Step(-1)); };
        _next.Click += async (_, _) => { Stop(); await Guard(() => Step(1)); };
        _latest.Click += (_, _) => { Stop(); _cursor = null; Reload(); };
        _play.Tick += async (_, _) => { if (!_busy) await Guard(() => Step(1)); };
        _playButton.Click += async (_, _) =>
        {
            if (_play.IsEnabled)
            { Stop(); return; }
            await Guard(async () =>
            {
                if ((_cursor ?? _lastMs) >= _lastMs)
                    await Move(_firstMs);
                if (_mode.SelectedIndex != 2 || _cursor == null)
                    return;
                _playButton.Content = "Pause";
                _play.Start();
            });
        };
        _clock.Tick += (_, _) => Tick();
        MainViewModel? observed = null;
        void OnReading(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainViewModel.Breakdown))
                UpdateLive();
        }
        void Observe(MainViewModel? vm)
        {
            if (observed != null)
                observed.PropertyChanged -= OnReading;
            observed = vm;
            if (observed != null)
                observed.PropertyChanged += OnReading;
        }
        DataContextChanged += (_, _) => { if (_clock.IsEnabled) Observe(DataContext as MainViewModel); };
        void OnSaved() => Dispatcher.UIThread.Post(Tick);
        AttachedToVisualTree += (_, _) => { Observe(DataContext as MainViewModel); recorder.Saved += OnSaved; _clock.Start(); Tick(); };
        DetachedFromVisualTree += (_, _) => { Observe(null); recorder.Saved -= OnSaved; _clock.Stop(); Stop(); };
        _rows.SelectionChanged += async (_, _) =>
        {
            if (_rows.SelectedItem is Trend t && !_busy)
            {
                _manual = true;
                _metric.SelectedItem = t.SystemMetric ? t.Name : "EXE • Private bytes";
                _image.Text = t.SystemMetric ? "" : t.Name;
                _manual = false;
                await Guard(RefreshData);
            }
        };
        _rows.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        var dates = Row(Label("From"), _a, Label("To"), _b, ActionButton("Apply dates", Custom));
        dates.IsVisible = false;
        var advanced = new Expander
        {
            Header = "Saved snapshots and export",
            Content = new StackPanel
            {
                Children ={
                Row(ActionButton("Save snapshot",Pin), _marks, ActionButton("Use as start",()=>Mark(true)),
                    ActionButton("Use as end",()=>Mark(false)),ActionButton("Remove bookmark",Unpin)),
                Row(ActionButton("Export CSV",Export),Label(_recorder.Folder))
            }
            }
        };
        var details = new StackPanel
        {
            IsVisible = false,
            Children ={
            Row(Label("Save every (s)"),_seconds,Label("Keep days (0 = all)"),_days,Label("Storage limit (MiB)"),_limit,
                _tags,ActionButton("Save settings",Save)), advanced
        }
        };
        var settingsButton = new Button { Content = "Options" };
        settingsButton.Click += (_, _) => details.IsVisible = !details.IsVisible;
        var reset = new Button { Content = "Reset view" };
        var backList = new Button { Content = "Back to list" };
        var playback = Row(_moment, _prev, _playButton, _next, _latest);
        backList.Click += (_, _) => _mode.SelectedIndex = _returnMode;
        var plot = ActionButton("Plot", RefreshData);
        _plotButton = plot;
        var apply = ActionButton("Apply", RefreshData);
        var growth = Row(Label("Min growth (MiB)"), _threshold, apply);
        var memory = Choice("Private WS", "Private bytes", "Working set");
        var ranking = Choice("Private WS", "Private bytes");
        _memory = memory;
        _ranking = ranking;
        var selectors = Row(backList, _mode, _tools, _group, memory, ranking, _measure, _sort, _rank, growth, _back);
        void Filters()
        {
            dates.IsVisible = _range.SelectedIndex == 6;
            playback.IsVisible = _mode.SelectedIndex == 2;
            backList.IsVisible = !Active;
            backList.Content = _mode.SelectedIndex == 2 && _returnMode != 0 ? "Back" : "Back to list";
            var compare = _mode.SelectedIndex is 7 or 1;
            _tools.IsVisible = Active;
            _group.IsVisible = compare;
            _measure.IsVisible = _mode.SelectedIndex == 7 && _group.SelectedIndex != 5;
            memory.IsVisible = _mode.SelectedIndex == 1 && _group.SelectedIndex != 5;
            ranking.IsVisible = _mode.SelectedIndex == 4;
            _sort.IsVisible = _mode.SelectedIndex is 7 or 3;
            _rank.IsVisible = _mode.SelectedIndex == 4;
            growth.IsVisible = _mode.SelectedIndex == 6;
            _image.IsVisible = plot.IsVisible = _metric.SelectedIndex >= AuditStore.Metrics.Length;
            _mapTip.IsVisible = _mode.SelectedIndex is 1 or 2;
        }
        Filters();
        foreach (var choice in new[] { _mode, _range, _metric, _group, memory, ranking, _measure, _sort, _rank })
        {
            choice.SelectionChanged += (_, _) =>
            {
                Filters();
                if (_manual || !_ready)
                    return;
                if (choice == _mode || choice == _range)
                {
                    Stop();
                    _cursor = null;
                    _returnMode = 0;
                    if (choice == _range)
                        _chart.Reset();
                    Filters();
                }
                if (choice == _metric)
                    _checked.Clear();
                if (choice == _range && _range.SelectedIndex == 6)
                    return;
                if (choice == _metric && _image.IsVisible)
                    return;
                Reload();
            };
        }

        reset.Click += (_, _) =>
        {
            Stop();
            _cursor = null;
            _returnMode = 0;
            _manual = true;
            _order = 3;
            _descending = true;
            _checked.Clear();
            AllApps();
            foreach (var box in new[] { _mode, _range, _metric, _group, memory, ranking, _measure, _sort, _rank })
                box.SelectedIndex = 0;
            _threshold.Text = "32";
            _image.Text = "";
            advanced.IsExpanded = details.IsVisible = false;
            _chart.Reset();
            _manual = false;
            Filters();
            Reload();
            if (Content is ScrollViewer scroll)
                scroll.ScrollToHome();
        };
        var top = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 12, 0) };
        top.Children.Add(Row(_toggle, _status, _range, settingsButton, reset));
        top.Children.Add(dates);
        top.Children.Add(details);
        top.Children.Add(_error);
        top.Children.Add(_summary);
        top.Children.Add(_composition);
        var chartControls = Row(_metric, _image, plot);
        top.Children.Add(chartControls);
        chartControls.Children.Add(_legend);
        top.Children.Add(_tip);
        top.Children.Add(_chart);
        selectors.Margin = new Thickness(0, 10, 0, 0);
        top.Children.Add(selectors);
        top.Children.Add(playback);
        top.Children.Add(_mapTip);
        top.Children.Add(_info);
        top.Children.Add(_header);
        top.Children.Add(_table);
        _columns.Margin = new Thickness(12, 5, 12, 0);
        _columns.IsVisible = false;
        top.Children.Add(_columns);

        _body.MinHeight = 220;
        top.Children.Add(_body);
        void Resize() => _body.Height = Math.Max(220, Bounds.Height - _body.Bounds.Y - 6);
        SizeChanged += (_, _) => Resize();
        _body.LayoutUpdated += (_, _) =>
        {
            if (_body.Bounds.Y > 0)
                Resize();
        };
        Content = new ScrollViewer { Content = top };
    }

    private void Tick()
    {
        UpdateLive();
        _toggle.Content = _recorder.Running ? "Stop" : "Start";
        _status.Text = !_recorder.Running ? "Stopped" :
            _recorder.Status.StartsWith("Recording error", StringComparison.Ordinal) ? _recorder.Status :
            _recorder.Remaining == 0 ? "Saving…" : $"Recording   ·   next in {_recorder.Remaining}s";
        _status.TextWrapping = TextWrapping.Wrap;
        ToolTip.SetTip(_status, _recorder.Status + Environment.NewLine + _recorder.Folder);
        if (!_busy && _revision != _recorder.Revision)
        {
            _revision = _recorder.Revision;
            if (!_ready)
                _ = Guard(Initialize);
            else if (_range.SelectedIndex != 6)
                Reload();
        }
    }

    private void Reload()
    {
        if (_queued)
            return;
        _queued = true;
        _ = Guard(() =>
        {
            _queued = false;
            return _range.SelectedIndex == 6 ? RefreshData() : Range();
        });
    }

    private Task Custom()
    {
        _manual = true;
        _range.SelectedIndex = 6;
        _manual = false;
        return RefreshData();
    }

    private static string Date(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString(Format, CultureInfo.InvariantCulture);
    private static long Parse(TextBox field) => DateTimeOffset.Parse(field.Text ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal).ToUnixTimeMilliseconds();
    private AuditStore Reader() => new(_recorder.Folder, false);
    private string Unit(long v) => _metric.SelectedItem is "handles" or "threads" or "processes" ? $"{v:N0}" : $"{v / 1048576d:N2} MiB";

    private void Stop()
    {
        _play.Stop();
        _playButton.Content = "Play";
    }

    private async Task Initialize()
    {
        using var db = Reader();
        var o = db.Options;
        _seconds.SelectedItem = o.Seconds.ToString(CultureInfo.InvariantCulture);
        _days.Text = o.Days.ToString(CultureInfo.InvariantCulture);
        _limit.Text = o.MiB.ToString(CultureInfo.InvariantCulture);
        _tags.IsChecked = o.Tags;
        _ready = true;
        await Range();
    }

    private async Task Range()
    {
        using var db = Reader();
        long last = db.Seek(long.MaxValue)?.Ms ?? throw new InvalidOperationException(_recorder.Status);
        _b.Text = Date(last);
        var minutes = _range.SelectedIndex switch { 0 => 1440, 1 => 10, 2 => 30, 3 => 60, 4 => 10080, _ => 0 };
        _a.Text = Date(db.Seek(minutes == 0 ? 0 : last - minutes * 60000L - 2000, false)!.Ms);
        await RefreshData();
    }

    private void ShowMoment(long ms)
    {
        _cursor = ms >= _lastMs ? null : ms;
        _moment.Text = $"Snapshot {At(ms)}" + (_cursor == null ? " · end" : "");
        _prev.IsEnabled = ms > _firstMs;
        _next.IsEnabled = _latest.IsEnabled = ms < _lastMs;
        _playButton.IsEnabled = _firstMs < _lastMs;
        _chart.CursorTime = ms;
        _chart.InvalidateVisual();
        if (_cursor == null)
            Stop();
    }

    private async Task Move(long ms)
    {
        var result = await Task.Run(() =>
        {
            using var db = Reader();
            var stamp = db.Seek(ms) ?? throw new InvalidOperationException("Snapshot expired. Choose Latest.");
            return (stamp.Ms, Breakdown.Build(db.Load(stamp.Id).Sample).Root);
        });
        if (_mode.SelectedIndex != 2)
            return;
        _map.Root = _root = result.Root;
        _map.Total = result.Root.Bytes;
        _mapTip.Text = "";
        _back.IsVisible = false;
        ShowMoment(result.Ms);
    }

    private async Task Step(int direction)
    {
        using var db = Reader();
        if (db.Seek((_cursor ?? _lastMs) + direction, direction < 0) is { } t && t.Ms >= _firstMs && t.Ms <= _lastMs)
            await Move(t.Ms);
        else
            Stop();
    }

    private async Task Save()
    {
        using var db = Reader();
        db.Configure(new(int.Parse((string)_seconds.SelectedItem!, CultureInfo.InvariantCulture),
            int.Parse(_days.Text!, CultureInfo.InvariantCulture), int.Parse(_limit.Text!, CultureInfo.InvariantCulture), _tags.IsChecked == true));
        if (!_recorder.Running)
            return;
        if (await Task.Run(() => _recorder.CaptureWhileRunning()) == 0)
        {
            throw new IOException(_recorder.Status);
        }
        await Range();
    }

    private async Task Pin()
    {
        if (!_recorder.Running)
            throw new InvalidOperationException("Start recording to capture a checkpoint.");
        var name = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (await Task.Run(() => _recorder.CaptureWhileRunning(name)) == 0)
        {
            throw new IOException(_recorder.Status);
        }
        await Range();
    }

    private async Task Mark(bool first)
    {
        if (_marks.SelectedItem is Stamp t)
        {
            (first ? _a : _b).Text = Date(t.Ms);
            if (Parse(_a) <= Parse(_b))
            {
                await Custom();
            }
        }
    }

    private async Task Unpin()
    {
        if (_marks.SelectedItem is Stamp t)
        {
            using var db = Reader();
            db.Unpin(t.Id);
            await RefreshData();
        }
    }

    private async Task Export()
    {
        var a = Parse(_a);
        var b = Parse(_b);
        if (a > b)
        {
            throw new InvalidOperationException("Start must precede end");
        }
        _error.Text = "Exporting…";
        _error.Text = await Task.Run(() =>
        {
            using var db = Reader();
            return db.Export(_recorder.Folder, a, b);
        });
    }

    private sealed record Entry(Change Change, double Unit, double Hours, double Fraction);
    private readonly Grid _columns = ChangeLine(null);

    private static Grid ChangeLine(Entry? entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1.2*,*,*,0.8*,0.8*,1.2*") };
        var c = entry?.Change;
        var unit = entry?.Unit ?? 1;
        string[] labels = c == null ? ["Name", "Change", "Before", "After", "Count", "%", "Per hour"] :
            [c.Name, $"{c.Delta / unit:+0.00;-0.00;0.00}", $"{c.A / unit:N2}", $"{c.B / unit:N2}", c.State,
                c.A == 0 ? "—" : $"{c.Rate:N1}", entry!.Hours > 0 ? $"{c.Delta / unit / entry.Hours:N2}" : "—"];
        if (entry != null)
        {
            ToolTip.SetTip(grid, $"{entry.Change.Name}  {entry.Change.Detail}  {(unit == 1 ? "count" : "MiB")}");
            var bar = new Border
            {
                Background = entry.Change.Delta > 0 ? Brushes.DarkOrange : Brushes.DeepSkyBlue,
                Opacity = 0.26,
                Width = 102 * entry.Fraction,
                CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            Grid.SetColumn(bar, 1);
            grid.Children.Add(bar);
        }
        for (int i = 0; i < labels.Length; i++)
        {
            var label = Label(labels[i]);
            label.Margin = new Thickness(4, 3);
            label.TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right;
            label.FontWeight = i == 1 || entry == null ? FontWeight.SemiBold : FontWeight.Normal;
            Grid.SetColumn(label, i);
            grid.Children.Add(label);
        }
        return grid;
    }

    private async Task RefreshData()
    {
        var a = Parse(_a);
        var b = Parse(_b);
        var metric = (string)_metric.SelectedItem!;
        var image = _image.Text ?? "";
        var group = (string)_group.SelectedItem!;
        var measure = (string)(_mode.SelectedIndex switch { 1 => _memory, 4 => _ranking, _ => _measure }).SelectedItem!;
        var sort = (string)_sort.SelectedItem!;
        var rank = (string)_rank.SelectedItem!;
        var mode = (string)_mode.SelectedItem!;
        if (mode == "Change map")
            sort = "Δ magnitude";
        var cursor = _cursor;
        var targets = Active || mode == "Snapshot map" ? _checked.ToArray() : [];
        var cached = _report is { Frames.Count: > 0 } reportCache && reportCache.Frames[0].Ms == a && reportCache.Frames[^1].Ms == b ? reportCache : null;
        var thresholdText = _threshold.Text;
        var data = await Task.Run(() =>
        {
            using var db = Reader();
            var first = db.Seek(a, false);
            var last = db.Seek(b);
            if (first == null || last == null || first.Ms > last.Ms)
            {
                throw new InvalidOperationException("No snapshots in this range");
            }
            var x = db.Load(first.Id);
            var y = db.Load(last.Id);
            List<AuditChart.Line> lines = targets.Length == 0
                ? [new(Caption(metric) + (string.IsNullOrEmpty(image) || !metric.StartsWith("EXE") ? "" : " · " + image), db.Plot(first.Ms, last.Ms, metric, image))]
                : targets.Select(k => new AuditChart.Line(k.Title, db.Plot(first.Ms, last.Ms,
                    k.Id == 0 ? "EXE • Private WS" : "Instance WS", k.Id == 0 ? k.Name : k.Id.ToString()), k)).ToList();
            ActivityReport? activity = null;
            var marks = db.Marks();
            long moment = last.Ms;
            MapNode? map = null;
            List<string> rows = [];
            List<Entry> entries = [];
            var samples = db.Number("SELECT count(*) FROM snap WHERE ms BETWEEN @p0 AND @p1", first.Ms, last.Ms);
            List<Trend>? trends = null;
            string header = "";
            var hours = (last.Ms - first.Ms) / 3600000d;
            if (mode == "Process activity")
            {
                activity = cached ?? db.Activity(first.Ms, last.Ms);
            }
            else if (samples == 1 && mode is "Change map" or "Compare endpoints" or "System")
            {
                header = "One snapshot. Comparison needs a second snapshot. Choose a longer period or keep recording.";
            }
            else if (mode == "Snapshot map")
            {
                var at = Math.Clamp(cursor ?? last.Ms, first.Ms, last.Ms);
                var left = db.Seek(at)!;
                var right = db.Seek(at, false)!;
                var chosen = at - left.Ms <= right.Ms - at ? left : right;
                moment = chosen.Ms;
                map = Breakdown.Build(chosen.Id == last.Id ? y.Sample : db.Load(chosen.Id).Sample).Root;
                header = "Tile size = private RAM at the selected time. Click a group to explore.";
            }
            else if (mode == "Lifetime")
            {
                header = "CHECK  Started         First seen      Last seen       Absent by       Process ← parent  •  CHECK = outlived observed parent";
                rows = db.Events(first.Ms, last.Ms);
            }
            else if (mode == "Trends")
            {
                if (!int.TryParse(thresholdText, out var threshold) || threshold < 0)
                    throw new ArgumentException("Enter a nonnegative integer for minimum growth.");
                trends = db.Trends(first.Ms, last.Ms, threshold * 1048576L);
                header = $"{trends.Count} matches · Average grew each quarter by a total of at least {threshold} MiB. " +
                    "Requires 2 samples per quarter and stable process count. " +
                    (trends.Count == 0 ? "Try a longer period or lower threshold." : "Select a row to plot its history.");
            }
            else if (mode == "Ranking")
            {
                header = "Apps by " + Caption(rank) + " · Average includes only snapshots where the app was present.";
                rows = db.Ranking(first.Ms, last.Ms, rank, measure == "Private bytes");
            }
            else
            {
                List<Change> changes;
                if (mode == "System")
                {
                    var before = db.Totals(first.Id);
                    var after = db.Totals(last.Id);
                    changes = AuditStore.Metrics.Where(k => before[k] != null && after[k] != null)
                        .Select(k => new Change(Caption(k), before[k]!.Value, after[k]!.Value, 1, 1)).ToList();
                }
                else if (group == "Pool tags")
                {
                    var oldTags = db.Tags(first.Id);
                    var newTags = db.Tags(last.Id);
                    if (oldTags.Count == 0 || newTags.Count == 0)
                    {
                        throw new InvalidOperationException("Both snapshots need pool tags. Enable recording and capture two checkpoints.");
                    }
                    changes = AuditAnalysis.CompareTags(oldTags, newTags);
                }
                else
                {
                    changes = AuditAnalysis.Compare(x, y, group, measure);
                }
                IEnumerable<Change> ordered = sort switch
                {
                    "Growth" => changes.Where(c => c.Delta > 0).OrderByDescending(c => c.Delta),
                    "Released" => changes.Where(c => c.Delta < 0).OrderBy(c => c.Delta),
                    "Current" => changes.OrderByDescending(c => c.B),
                    "Relative" => changes.OrderByDescending(c => c.Rate),
                    "Count" => changes.OrderByDescending(c => c.After),
                    _ => changes.OrderByDescending(c => Math.Abs(c.Delta)),
                };
                if (mode == "Change map")
                {
                    map = AuditAnalysis.Difference(ordered);
                    header = map.Bytes == 0 ? "No changes between these snapshots." : "Tile size shows absolute change     + Growth     − Released";
                    if (map.Bytes == 0)
                        map = null;
                }
                else
                {
                    var counts = group != "Pool tags" && measure is "Handles" or "Threads";
                    header = mode == "System" ? "MiB or counts" : counts ? measure : "MiB";
                    var max = Math.Max(1, changes.Select(c => Math.Abs(c.Delta)).DefaultIfEmpty().Max());
                    foreach (var c in ordered)
                    {
                        double unit = (mode == "System" ? c.Name is "handles" or "threads" or "processes" : group != "Pool tags" && measure is "Handles" or "Threads") ? 1 : 1048576;
                        entries.Add(new Entry(c, unit, hours, Math.Abs((double)c.Delta) / max));
                    }
                }
            }
            return (first, last, moment, entries, samples, delta: y.Sample.System.Used - x.Sample.System.Used, lines, activity, marks, map, header, rows, trends, y.Sample.System, y.Sample.Processes.Count, y.Boot);
        });
        _firstMs = data.first.Ms;
        _lastMs = data.last.Ms;
        if (mode == "Snapshot map" && _mode.SelectedIndex == 2)
            ShowMoment(data.moment);
        else
            _chart.CursorTime = null;
        _a.Text = Date(data.first.Ms);
        _b.Text = Date(data.last.Ms);
        _marks.ItemsSource = data.marks;
        _summary.TextWrapping = TextWrapping.Wrap;
        _summary.Text = $"RAM at end   {data.System.Used / 1073741824d:N2} GiB    {data.delta / 1048576d:+0.0;-0.0;0.0} MiB     ·     {data.Count} processes     ·     {data.samples} snapshots";
        DisplayChart(data.lines, data.first.Ms, data.last.Ms, metric, image);
        _tip.TextWrapping = TextWrapping.Wrap;
        _tip.Text = $"Saved {At(data.first.Ms)} → {At(data.last.Ms)}    ·    Click for snapshot · Drag to zoom · Double-click to reset";
        _report = data.activity;
        _composition.IsVisible = _info.IsVisible = _table.IsVisible = _report != null;
        _metric.IsVisible = targets.Length == 0;
        _plotButton.IsVisible = _image.IsVisible = targets.Length == 0 && _metric.SelectedIndex >= AuditStore.Metrics.Length;
        if (_report is { } report)
        {
            var f = report.Frames;
            _composition.Text = (data.samples == 1 ? "One snapshot · " : "") +
                $"Maximum {M(f.Max(x => x.Used))} MiB   ·   Available {M(data.System.Available)}   ·   Private {M(f[^1].Private)}   ·   Other {M(f[^1].Used - f[^1].Private)} MiB";
        }
        _back.IsVisible = false;
        _header.FontFamily = _rows.FontFamily;
        _header.FontSize = 13;
        _header.Margin = new Thickness(12, 0, 0, 0);
        _header.Text = data.entries.Count == 0 && data.rows.Count == 0 && data.trends == null && data.map == null && data.samples > 1 && mode != "Change map"
            ? "No results for this range and filter." : data.header;
        _body.Children.Clear();
        _mapTip.Text = "";
        _map.Root = _root = data.map;
        _map.Total = data.map?.Bytes ?? 0;
        _columns.IsVisible = data.entries.Count > 0;
        _header.IsVisible = true;
        if (_columns.IsVisible)
            _header.Text = "Change = end minus start. Per hour = change divided by hours in the period.";
        if ((mode is "Ranking" or "Change map" or "Compare endpoints") && (mode == "Ranking" || group != "Pool tags"))
        {
            _header.Text += measure switch
            {
                "Private bytes" => " Private commit includes memory outside physical RAM.",
                "Private WS" => " Private RAM excludes shared pages.",
                _ => ""
            };
        }
        ((TextBlock)_columns.Children[0]).Text = _columns.IsVisible ? $"Name  ·  {data.header}" : "Name";
        _rows.ItemsSource = null;
        _rows.ItemTemplate = _columns.IsVisible
            ? new Avalonia.Controls.Templates.FuncDataTemplate<Entry>((entry, _) => ChangeLine(entry)) : null;
        _rows.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, _columns.IsVisible ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        _rows.ItemsSource = _columns.IsVisible ? data.entries : data.trends is null ? data.rows : data.trends;
        if (_report != null)
        {
            BindActivity();
            _body.Children.Add(_activity);
        }
        else
        { _body.Children.Add(data.map == null ? _rows : _map); }
    }
}
