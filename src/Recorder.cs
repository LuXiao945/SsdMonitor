using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SsdMonitor;

/// <summary>定时记录器：按间隔读取 SMART 并落盘，跨天时导出前一天</summary>
public class Recorder : IDisposable
{
    // 每次启动程序生成一次。手动采样、修改设置和跨午夜均沿用同一标识。
    private static readonly long SessionId = DateTime.UtcNow.Ticks;
    private readonly object _lock = new();
    private System.Threading.Timer _timer;
    private AppSettings _settings;
    private List<DiskInfo> _disks;
    private DateTime _day = DateTime.Today;
    private bool _ticking;
    private bool _pausedForUpdate;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public class DayAgg
    {
        public double? FirstRead, FirstWrite, LastRead, LastWrite;
        public int? MinTemp, MaxTemp;
        public int Count;
    }

    private readonly Dictionary<string, DayAgg> _aggs = new();
    private readonly Dictionary<string, SmartSample> _lastSamples = new();
    private (double? CpuC, double? GpuC) _latestTemperatures;

    public (double? CpuC, double? GpuC) LatestTemperatures
    {
        get { lock (_lock) return _latestTemperatures; }
    }

    public DateTime? LastTickTime { get; private set; }
    public DateTime NextTickTime { get; private set; }
    public bool IsRunning { get; private set; }
    public event Action Updated;   // 每次记录完成(后台线程触发)

    public Recorder(AppSettings settings, List<DiskInfo> disks)
    {
        _settings = settings;
        _disks = disks.Where(d => d.IsSsd).ToList();
        LoadTodayAggs();
    }

    public void Start()
    {
        lock (_lock)
        {
            if (IsRunning || _disks.Count == 0) return;
            IsRunning = true;
            NextTickTime = DateTime.Now.AddSeconds(_settings.IntervalSeconds);
            _timer = new System.Threading.Timer(state => _ = TickAsync(false), null,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(Math.Max(5000, _settings.IntervalSeconds * 1000)));
        }
        AppLog.Post($"开始记录，间隔 {_settings.IntervalValue:0.#} {_settings.IntervalUnit}，共 {_disks.Count} 块硬盘");
    }

    /// <summary>设置变更后重启(重新加载硬盘列表与间隔)</summary>
    public void Restart(AppSettings settings, List<DiskInfo> disks)
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            IsRunning = false;
            _settings = settings;
            _disks = disks.Where(d => d.IsSsd).ToList();
            _latestTemperatures = default;
        }
        _aggs.Clear();
        _lastSamples.Clear();
        _day = DateTime.Today;
        LoadTodayAggs();
        Start();
    }

    public void RecordNow() => _ = Task.Run(() => TickAsync(true));

    internal async Task PauseForUpdateAsync(CancellationToken token)
    {
        lock (_lock) _pausedForUpdate = true;
        while (true)
        {
            lock (_lock) if (!_ticking) return;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    internal void ResumeAfterUpdateFailure()
    {
        lock (_lock) _pausedForUpdate = false;
    }

    private async Task TickAsync(bool manual)
    {
        lock (_lock)
        {
            if (!IsRunning || _pausedForUpdate || _disks.Count == 0) return;
            if (_ticking)
            {
                if (manual) AppLog.Post("正在采样，本次记录即将完成");
                return;
            }
            _ticking = true;
        }
        try
        {
            // 和任务管理器的进程页一样按整机统计，每轮只采一次，所有硬盘共用。
            var leaders = await ProcessUsageSampler.CaptureAsync().ConfigureAwait(false);
            DoTick(manual, leaders);
        }
        catch (Exception ex) { AppLog.Post("采样失败: " + ex.Message); }
        finally { lock (_lock) _ticking = false; }
    }

    private void DoTick(bool manual, ProcessLeaders leaders)
    {
        List<DiskInfo> disks;
        AppSettings settings;
        lock (_lock)
        {
            if (!IsRunning) return;
            disks = new List<DiskInfo>(_disks);
            settings = _settings;
        }
        if (disks.Count == 0) return;

        // 日期变化：先把“刚结束的那一天”导出
        DateTime today = DateTime.Today;
        if (_day != today)
        {
            DateTime finishedDay = _day;
            foreach (var disk in disks)
            {
                string msg = DailyExporter.ExportDay(settings, disk, finishedDay);
                if (!string.IsNullOrEmpty(msg)) AppLog.Post(msg);
            }
            _day = today;
            _aggs.Clear();
            LoadTodayAggs();
        }

        // CPU/GPU 属于整机，每轮只读一次，各硬盘记录共享相同的温度快照。
        var temperatures = HardwareTemperatureReader.Read();
        lock (_lock) _latestTemperatures = temperatures;
        var sataAttrs = disks.Any(d => !d.IsNvme) ? DiskEnumerator.ReadSataSmartAttributes() : null;
        int okCount = 0;
        var parts = new List<string>();
        foreach (var disk in disks)
        {
            var sample = SmartReader.Read(disk, sataAttrs);
            lock (_lock) _lastSamples[disk.Serial] = sample;
            if (sample.Ok)
            {
                okCount++;
                SaveRecordFor(sample, disk.Serial, settings, leaders, temperatures);
                UpdateAgg(disk.Serial, sample);
                string temp = sample.TempC == null ? "--°C" : $"{sample.TempC}°C";
                string w = sample.WriteBytes == null ? "--GB" : $"{sample.WriteBytes.Value / 1e9:F2}GB";
                parts.Add($"{ShortModel(disk.Model)} {temp} 写{w}");
            }
        }

        LastTickTime = DateTime.Now;
        NextTickTime = LastTickTime.Value.AddSeconds(settings.IntervalSeconds);
        string suffix = manual ? "（手动）" : "";
        AppLog.Post($"记录完成{suffix}：成功 {okCount}/{disks.Count} 块 | " + (parts.Count > 0 ? string.Join("；", parts) : "全部失败"));
        try { Updated?.Invoke(); } catch { }
    }

    public List<string> GetSelectedSerials()
    {
        lock (_lock) return _disks.Select(d => d.Serial).ToList();
    }

    public DayAgg GetDayAgg(string serial)
    {
        lock (_lock) return _aggs.TryGetValue(serial, out var a) ? Clone(a) : new DayAgg();
    }

    public SmartSample GetLastSample(string serial)
    {
        lock (_lock) return _lastSamples.TryGetValue(serial, out var s) ? s : null;
    }

    public int GetTodayCount(string serial)
    {
        lock (_lock) return _aggs.TryGetValue(serial, out var a) ? a.Count : 0;
    }

    internal static void SaveRecordFor(SmartSample sample, string serial, AppSettings settings, ProcessLeaders leaders,
        (double? CpuC, double? GpuC) temperatures = default)
    {
        try
        {
            string file = DailyExporter.RecordFile(settings.DataPath, sample.Time, serial);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.AppendAllText(file, JsonSerializer.Serialize(new RecordEntry
            {
                Time = sample.Time,
                SessionId = SessionId,
                IntervalSeconds = settings.IntervalSeconds,
                Leaders = leaders,
                CpuTempC = temperatures.CpuC,
                GpuTempC = temperatures.GpuC,
                ReadBytes = sample.ReadBytes,
                WriteBytes = sample.WriteBytes,
                TempC = sample.TempC,
            }, JsonOpts) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            AppLog.Post("写入记录文件失败: " + ex.Message);
        }
    }

    private void UpdateAgg(string serial, SmartSample s)
    {
        lock (_lock)
        {
            if (!_aggs.TryGetValue(serial, out var a))
            {
                a = new DayAgg();
                _aggs[serial] = a;
            }
            if (a.Count == 0)
            {
                a.FirstRead = s.ReadBytes;
                a.FirstWrite = s.WriteBytes;
            }
            a.LastRead = s.ReadBytes;
            a.LastWrite = s.WriteBytes;
            if (s.TempC != null)
            {
                if (a.MinTemp == null || s.TempC < a.MinTemp) a.MinTemp = s.TempC;
                if (a.MaxTemp == null || s.TempC > a.MaxTemp) a.MaxTemp = s.TempC;
            }
            a.Count++;
        }
    }

    private void LoadTodayAggs()
    {
        foreach (var disk in _disks)
        {
            string file = DailyExporter.RecordFile(_settings.DataPath, DateTime.Today, disk.Serial);
            if (!File.Exists(file)) continue;
            foreach (string line in File.ReadAllLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var e = JsonSerializer.Deserialize<RecordEntry>(line);
                    if (e != null) UpdateAgg(disk.Serial, new SmartSample
                    {
                        Time = e.Time,
                        ReadBytes = e.ReadBytes,
                        WriteBytes = e.WriteBytes,
                        TempC = e.TempC,
                    });
                }
                catch { }
            }
        }
        if (_aggs.Count > 0)
            AppLog.Post($"已载入今日记录 {_aggs.Values.Sum(a => a.Count)} 条");
    }

    private static DayAgg Clone(DayAgg a) => new()
    {
        FirstRead = a.FirstRead, FirstWrite = a.FirstWrite,
        LastRead = a.LastRead, LastWrite = a.LastWrite,
        MinTemp = a.MinTemp, MaxTemp = a.MaxTemp, Count = a.Count,
    };

    private static string ShortModel(string model)
        => model.Length > 20 ? model.Substring(0, 20) + "…" : model;

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            IsRunning = false;
        }
    }
}
