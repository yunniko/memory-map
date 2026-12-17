using System.Runtime.Versioning;
using MemoryMap.Core;
using MemoryMap.Windows;

namespace MemoryMap.App;

[SupportedOSPlatform("windows")]
internal sealed class AuditRecorder : IDisposable
{
    internal string Folder { get; }
    private static string DefaultFolder => Environment.GetEnvironmentVariable("MEMORY_MAP_HISTORY") is { Length: > 0 } dir
        ? Path.GetFullPath(dir)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MemoryMap", "History");

    private readonly IMemorySampler _sampler;
    private Timer? _timer;
    private volatile bool _running;
    private long _due, _revision;
    public bool Running => _running;
    public event Action? Saved;
    public long Revision => Interlocked.Read(ref _revision);
    public long Remaining => Math.Max(0, (Interlocked.Read(ref _due) - Environment.TickCount64 + 999) / 1000);
    private readonly Lock _gate = new();
    private AuditStore? _store;
    private FileStream? _writer;
    private bool _disposed;
    private string? _boot;
    private long _nextTags;
    private volatile string _status = "Starting…";
    public string Status => _status;

    public AuditRecorder(IMemorySampler sampler, string? folder = null, bool start = true)
    {
        Folder = folder ?? DefaultFolder;
        _sampler = sampler;
        if (start)
            Start();
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _running)
                return;
            _running = true;
            _status = "Starting…";
            Schedule(0);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _running = false;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Schedule(int seconds)
    {
        _timer?.Dispose();
        Interlocked.Exchange(ref _due, Environment.TickCount64 + seconds * 1000L);
        Timer? pending = null;
        pending = new Timer(_ =>
        {
            lock (_gate)
            {
                if (_running && _timer == pending)
                    Capture();
            }
        });
        _timer = pending;
        pending.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
    }

    public long CaptureWhileRunning(string mark = "")
    {
        lock (_gate)
            return _running ? Capture(mark) : 0;
    }

    public long Capture(string mark = "")
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }
            var interval = 30;
            try
            {
                Directory.CreateDirectory(Folder);
                _writer ??= File.Open(Path.Combine(Folder, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _boot ??= AuditNative.Boot();
                _store ??= new AuditStore(Folder);
                var o = _store.Options;
                interval = o.Seconds;
                var sample = _sampler.Sample();
                List<PoolEntry>? tags = null;
                string state = o.Tags ? "waiting" : "off";
                if (o.Tags && (Environment.TickCount64 >= _nextTags || mark != ""))
                {
                    try
                    {
                        tags = AuditNative.Pools();
                        state = "ok";
                    }
                    catch (Exception ex)
                    {
                        state = ex.Message;
                    }
                    _nextTags = Environment.TickCount64 + 300000;
                }
                var id = _store.Write(sample, _boot, o, mark, tags, state);
                _status = $"Saved #{id}  •  {sample.Taken:HH:mm:ss}  •  every {interval}s  •  {_store.Disk / 1048576d:N1} MiB  •  tags {state}";
                Interlocked.Increment(ref _revision);
                Saved?.Invoke();
                return id;
            }
            catch (Exception ex)
            {
                _status = "Recording error • " + ex.Message;
                return 0;
            }
            finally
            {
                if (_running)
                    Schedule(interval);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Stop();
            _store?.Dispose();
            _writer?.Dispose();
        }
    }
}
