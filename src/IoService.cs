namespace SsdMonitor;

// 只有主进程接触用户配置和数据目录。辅助进程仅返回按分钟汇总的计数。
internal static class IoService
{
    private static readonly object Gate = new();
    private static System.Threading.Timer _timer;
    private static AppSettings _settings;
    private static DateTime _lastDay;
    private static bool _tracing;
    private static readonly Queue<IoBatch> Unsaved = new();
    internal static volatile string Status = "进程读写已关闭";

    internal static void Configure(AppSettings settings)
    {
        lock (Gate)
        {
            if (_settings != null && _settings.TrackIo == settings.TrackIo &&
                _settings.DataPath == settings.DataPath && _tracing)
            {
                _settings = settings;
                return;
            }
            Stop();
            if (!settings.TrackIo) return;
            _settings = settings;
            Status = "正在启动进程读写分析";
            _timer = new System.Threading.Timer(_ => Poll(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        }
    }

    internal static void FlushNow()
    {
        lock (Gate) if (_tracing) Poll();
    }

    private static void Poll()
    {
        lock (Gate)
        {
            if (_settings == null) return;
            try
            {
                var batch = CpuTemperatureReader.Host.Trace(start: !_tracing);
                _tracing = batch.Error == null;
                Commit(batch, false);
                string next = batch.Error ?? $"进程读写 · {DateTime.Now:HH:mm:ss}";
                if (batch.Error != null && next != Status) AppLog.Post(next);
                Status = next;
            }
            catch (Exception e)
            {
                string next = "进程统计异常 · " + e.Message;
                if (next != Status) AppLog.Post(next);
                Status = next;
            }
        }
    }

    private static void Commit(IoBatch batch, bool finish)
    {
        if (batch.Lost > 0) AppLog.Post($"进程读写丢失 {batch.Lost:N0} 个事件，该时段统计不完整");
        if (batch.Items.Count != 0 || batch.Lost != 0)
        {
            if (Unsaved.Count >= 60)
            {
                var discarded = Unsaved.Dequeue();
                batch = batch with { Lost = batch.Lost + discarded.Lost +
                    discarded.Items.Sum(r => r.Amount.Reads + r.Amount.Writes) };
                AppLog.Post("存储目录持续不可写，已丢弃最早的未保存批次");
            }
            Unsaved.Enqueue(batch);
        }
        while (Unsaved.TryPeek(out var first))
        {
            IoStore.Save(_settings, App.Disks, first, DateTime.Now);
            Unsaved.Dequeue();
        }
        var now = DateTime.Now;
        if (_lastDay != now.Date || finish)
        {
            IoStore.Maintain(_settings, now);
            IoStore.ExportDue(_settings, now, finish);
            _lastDay = now.Date;
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            if (_settings == null) return;
            _timer?.Dispose();
            _timer = null;
            try
            {
                var last = _tracing ? CpuTemperatureReader.Host.Trace(stop: true) : new IoBatch([], 0);
                Commit(last, true);
            }
            catch (Exception e) { AppLog.Post("进程统计收尾失败 · " + e.Message); }
            _settings = null;
            _tracing = false;
            _lastDay = default;
            Unsaved.Clear();
            Status = "进程读写已关闭";
        }
    }
}
