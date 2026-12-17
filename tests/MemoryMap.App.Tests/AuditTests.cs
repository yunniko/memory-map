using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MemoryMap.Core;
using MemoryMap.Windows;

namespace MemoryMap.App.Tests;

public class AuditTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void Real_snapshot_reopen_identity_gaps_and_retention()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var sampler = new WindowsMemorySampler();
        var boot = AuditNative.Boot();
        var s = sampler.Sample();
        using var self = Process.GetCurrentProcess();
        var p = s.Processes.Single(x => x.Pid == self.Id);
        Assert.Equal(self.StartTime.ToUniversalTime(), p.StartTime.UtcDateTime);
        Assert.InRange(Math.Abs(p.WorkingSet - self.WorkingSet64), 0, 32000000);
        Assert.InRange(Math.Abs(p.PrivateCommit - self.PrivateMemorySize64), 0, 32000000);
        Assert.True(p.Handles > 0 && p.Threads > 0);
        var o = new AuditOptions();
        long first;
        using (var db = new AuditStore(_dir.FullName))
        {
            db.Configure(o);
            first = db.Write(s, boot, o, "baseline");
        }
        using var store = new AuditStore(_dir.FullName);
        Assert.Equal(o, store.Options);
        var a = store.Load(first);
        Assert.Equal(p, a.Sample.Processes.Single(x => x.Pid == self.Id));
        Assert.Equal(s.System.Used, store.Totals(first)["used"]);
        var child = p with { Pid = 999999, ParentPid = p.Pid, StartTime = p.StartTime.AddSeconds(1) };
        store.Write(s with { Taken = s.Taken.AddMinutes(5), Processes = [p, child] }, boot, o);
        var t = s with { Taken = s.Taken.AddDays(8), Processes = [p with { StartTime = p.StartTime.AddHours(1) }, child] };
        var tag = new PoolEntry("Test", "Paged", 11, 5, 800);
        var second = store.Write(t, boot, o, "", [tag]);
        Assert.Equal(tag, Assert.Single(store.Tags(second)));
        var b = store.Load(second);
        Assert.Contains(AuditAnalysis.Compare(a, b, "Process", "Handles"), c => c.State == "NEW");
        Assert.Contains(store.Events(0, long.MaxValue), x => x.StartsWith("CHECK", StringComparison.Ordinal));
        var end = t.Taken.AddMinutes(5);
        store.Write(t with { Taken = end }, Guid.NewGuid().ToString("N"), o);
        var plot = store.Plot(s.Taken.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds(), "used", "");
        Assert.Contains(plot, x => x.Boot);
        Assert.Contains(plot, x => x.Gap);
        Assert.NotEmpty(store.Ranking(0, long.MaxValue, "Peak", false));
        Assert.Equal(3, Directory.GetFiles(store.Export(_dir.FullName, 0, long.MaxValue)).Length);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => { if (OperatingSystem.IsWindows()) store.Write(t, boot, o, "", [tag, tag]); });
        Assert.Equal(4, store.Number("SELECT count(*) FROM snap"));
        store.Write(s with { Taken = s.Taken.AddDays(30) }, boot, o);
        Assert.Equal(2, store.Number("SELECT count(*) FROM snap"));
        Assert.Equal(first, Assert.Single(store.Marks()).Id);
        for (int i = 0; i < 12; i++)
            store.Write(s with { Taken = s.Taken.AddDays(31).AddMinutes(i), Processes = [p with { PrivateCommit = (10L + i) * 1048576 }] }, boot, o);
        var start = s.Taken.AddDays(31);
        var trends = store.Trends(start.ToUnixTimeMilliseconds(), start.AddMinutes(11).ToUnixTimeMilliseconds(), 8 * 1048576);
        Assert.Equal(p.ImageName, Assert.Single(trends).Name);
        Assert.Empty(store.Trends(start.ToUnixTimeMilliseconds(), start.AddMinutes(11).ToUnixTimeMilliseconds(), 10 * 1048576));
    }

    [Fact]
    public void Eight_days_at_five_minute_intervals()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("AUDIT_STRESS") != "1")
            return;
        using var sampler = new WindowsMemorySampler();
        var boot = AuditNative.Boot();
        var s = sampler.Sample();
        using var db = new AuditStore(_dir.FullName);
        var watch = Stopwatch.StartNew();
        var o = new AuditOptions();
        for (int i = 0; i <= 2304; i++)
            db.Write(s with { Taken = s.Taken.AddMinutes(i * 5) }, boot, o);
        var written = watch.ElapsedMilliseconds;
        Assert.Equal(2305L * s.Processes.Count, db.Number("SELECT count(*) FROM reading"));
        Assert.NotEmpty(db.Ranking(0, long.MaxValue, "Peak", false));
        Assert.NotEmpty(db.Events(0, long.MaxValue));
        Assert.InRange(db.Plot(s.Taken.ToUnixTimeMilliseconds(), s.Taken.AddDays(8).ToUnixTimeMilliseconds(), "used", "").Count, 900, 901);
        var tags = AuditNative.Pools();
        Assert.NotEmpty(tags);
        var id = db.Write(s with { Taken = s.Taken.AddDays(9) }, boot, o, "", tags, "ok");
        Assert.Equal(tags.Count, db.Tags(id).Count);
        if (Environment.GetEnvironmentVariable("AUDIT_SHOTS") is { } dir)
            File.WriteAllText(Path.Combine(dir, "stress.txt"), $"processes={s.Processes.Count} db={db.Disk} writeMs={written} totalMs={watch.ElapsedMilliseconds} tags={tags.Count}");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void SeedHistory(MemorySnapshot template)
    {
        const long mib = 1024 * 1024;
        var start = DateTimeOffset.UtcNow.AddMinutes(-14);
        var boot = AuditNative.Boot();
        using var store = new AuditStore(_dir.FullName);

        ProcessSample Process(int pid, string name, long size) =>
            new(pid, name, ProcessKind.App, start.AddMinutes(-1), size, size, size);

        for (var i = 0; i < 14; i++)
        {
            var processes = new List<ProcessSample>
            {
                Process(42002, "atlas.exe", (40 + i * 10) * mib),
                Process(42003, "atlas.exe", 32 * mib),
                Process(42004, "cedar.exe", 24 * mib),
                Process(42005, "river.exe", 16 * mib),
            };
            if (i is > 0 and < 13)
            {
                processes.Add(Process(42001, "atlas.exe", 22 * mib));
            }

            var system = template.System with { Available = Math.Max(0, template.System.Available - i * 10 * mib) };
            var snapshot = new MemorySnapshot(start.AddMinutes(i), system, processes);
            Assert.True(store.Write(snapshot, boot, new AuditOptions()) > 0);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Analytics_tab_tracks_recording(bool populated)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var sampler = new WindowsMemorySampler();
        using var recorder = new AuditRecorder(sampler, _dir.FullName, start: false);
        if (populated)
            SeedHistory(sampler.Sample());
        else
            Assert.True(recorder.Capture("point") > 0, recorder.Status);
        var window = new MainWindow { DataContext = new MainViewModel() };
        async Task Wait(Func<bool> done)
        {
            for (int i = 0; i < 500; i++)
            {
                Dispatcher.UIThread.RunJobs();
                if (done())
                    return;
                await Task.Delay(10);
            }
            Assert.Fail(string.Join(" | ", window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).TakeLast(24)));
        }
        try
        {
            window.AttachAudit(recorder);
            window.Show();
            var tabs = window.FindControl<TabControl>("Views")!;
            tabs.SelectedIndex = 5;
            var panel = (AuditPanel)((TabItem)tabs.Items[5]!).Content!;
            IEnumerable<T> Find<T>() => panel.GetVisualDescendants().OfType<T>();
            void Shot(int width, int height, string id)
            {
                window.Width = width;
                window.Height = height;
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame();
                if (Environment.GetEnvironmentVariable("AUDIT_SHOTS") is { } dir)
                    frame!.Save(Path.Combine(dir, $"history-{id}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            await Wait(() => Find<ListBox>().Any());
            if (populated)
            {
                Find<ComboBox>().Single(c => Equals(c.SelectedItem, "Last 24 hours")).SelectedIndex = 5;
                await Wait(() => Find<TextBlock>().Any(t => t.Text?.Contains("14 snapshots") == true));
            }
            foreach (var width in new[] { 560, 610, 770, 780, 800, 1200 })
                Shot(width, width == 560 ? 460 : 800, width.ToString());
            var mode = Find<ComboBox>().Single(c => Equals(c.SelectedItem, "Process activity"));
            void Click(string name) => Find<Button>().Single(b => Equals(b.Content, name) && b.IsVisible)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (!populated)
            {
                Assert.Contains(Find<TextBlock>(), t => t.Text?.Contains("One snapshot") == true);
            }
            else
            {
                Assert.NotEmpty(Find<ListBox>().Single().Items);
                var search = Find<TextBox>().Single(t => t.PlaceholderText == "Find EXE or PID");
                var filter = Find<ComboBox>().Single(c => c.Items.Contains("Selected") && c.IsVisible);
                filter.SelectedIndex = 2;
                search.Text = "42001";
                var list = Find<ListBox>().Single();
                await Wait(() => list.Items.Count == 1);
                var closed = Assert.IsType<ActivityRow>(list.Items[0]);
                Assert.True(closed.Closed);
                Assert.Equal(0, closed.End);
                Assert.Equal(0, closed.Initial);
                Assert.Equal(22, closed.Peak / 1048576d);
                list.SelectedIndex = 0;
                await Wait(() => Find<TextBlock>().Any(t => t.Text?.Contains("RAM vs before") == true));
                var check = Find<CheckBox>().Single(c => c.IsVisible && c.Width == 30);
                check.IsChecked = true;
                check.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Wait(() => Find<Button>().Any(b => Equals(b.Content, "Clear lines")));
                Shot(1000, 920, "closed");
                Shot(560, 900, "detail");
                Find<Button>().Single(b => Equals(b.Content, "Clear lines")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                filter.SelectedIndex = 0;
                search.Text = "";
                await Wait(() => list.Items.Count > 1);
                var count = list.Items.Count;
                var app = list.Items.Cast<ActivityRow>().First(r => r.Instances > 1 && r.AtEnd > 0);
                Assert.InRange(app.Concurrent, app.AtEnd, app.Instances);
                list.SelectedItem = app;
                Click($"View processes ({app.Instances})");
                await Wait(() => list.Items.Count == app.Instances);
                Assert.All(list.Items.Cast<ActivityRow>(), r => Assert.True(r.Key.Id != 0));
                Click("All apps");
                await Wait(() => list.Items.Count == count);
                foreach (var item in list.Items.Cast<ActivityRow>().Take(3))
                {
                    var c = Find<CheckBox>().First(c => c.Width == 30 && c.IsChecked != true);
                    c.IsChecked = true;
                    c.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Wait(() => Find<TextBlock>().Any(t => t.Text == "● " + item.Key.Title));
                }
                Shot(1000, 860, "apps");
                var plot = Find<AuditChart>().Single();
                var point = plot.TranslatePoint(new Point(230, 70), window)!.Value;
                window.MouseMove(point);
                Shot(1000, 860, "hover");
                window.MouseDown(point, Avalonia.Input.MouseButton.Left);
                window.MouseUp(point, Avalonia.Input.MouseButton.Left);
                await Wait(() => mode.SelectedIndex == 2 && plot.CursorTime != null && plot.CursorTime < plot.Latest);
                Shot(1000, 860, "moment");
                Click("Latest");
                await Wait(() => plot.CursorTime == plot.Latest);
                Click("Play");
                await Wait(() => Find<Button>().Any(b => Equals(b.Content, "Pause")));
                var firstTime = plot.CursorTime;
                await Wait(() => plot.CursorTime > firstTime);
                Click("Pause");
                Click("Back to list");
                await Wait(() => Find<ListBox>().Any());
                Click("Clear lines");
                await Wait(() => !Find<Button>().Any(b => Equals(b.Content, "Clear lines")));
                foreach (int view in new[] { 4, 5, 7, 3 })
                {
                    mode.SelectedIndex = view;
                    await Wait(() => Find<ListBox>().Any(b => b != list && b.Items.Count > 0));
                    Shot(1000, 800, "mode" + view);
                    Click("Back to list");
                    await Wait(() => Find<ListBox>().Any(b => b == list));
                }
                mode.SelectedIndex = 1;
                await Wait(() => Find<TreemapControl>().Any(m => m.Scene.Tiles.Count > 0));
                Shot(1000, 800, "diff");
                mode.SelectedIndex = 6;
                await Wait(() => Find<ListBox>().Any());
                Assert.Contains(Find<TextBlock>(), t => t.Text?.Contains("quarter") == true);
            }
            mode.SelectedIndex = 0;
            await Wait(() => Find<ComboBox>().Any(c => Equals(c.SelectedItem, "EXE") && c.IsVisible));
            var previous = recorder.Revision;
            var start = Find<Button>().First(b => Equals(b.Content, "Start"));
            start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Wait(() => recorder.Revision > previous && Equals(start.Content, "Stop"));
            await Wait(() => Find<TextBlock>().Any(t => t.Text?.Contains(!populated ? "2 snapshots" : "15 snapshots") == true));
            var chart = Find<AuditChart>().Single();
            Assert.Same(window.DataContext, panel.DataContext);
            var stamp = chart.Latest;
            var fresh = sampler.Sample() with { Taken = DateTimeOffset.FromUnixTimeMilliseconds(stamp + 1000) };
            ((MainViewModel)window.DataContext!).Apply(MemoryMap.Core.Breakdown.Build(fresh));
            await Wait(() => chart.Latest > stamp);
            Shot(920, 740, "running");
            start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Wait(() => !recorder.Running && Equals(start.Content, "Start"));
            var frozen = chart.Latest;
            ((MainViewModel)window.DataContext!).Apply(MemoryMap.Core.Breakdown.Build(fresh with { Taken = fresh.Taken.AddSeconds(1) }));
            Assert.Equal(frozen, chart.Latest);
            Assert.Equal(0, recorder.CaptureWhileRunning());
            mode.SelectedIndex = 2;
            await Wait(() => Find<TreemapControl>().Any(m => m.Scene.Tiles.Count > 0));
        }
        finally { window.Close(); }
    }
}
