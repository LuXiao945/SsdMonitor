namespace SsdMonitor;

// 由 ETW 消费线程独占。只保留尚未回写的文件字节区间和临时标识，不保存文件路径。
internal sealed class WriteBackTracker
{
    private const int MaxFiles = 8192, MaxRanges = 1024, MaxRuns = 65536;
    private const double MaxAge = 120000, MaxIoLatency = 10000;
    private sealed class FileWrites(int disk, string name, int path)
    {
        internal readonly int Disk = disk, Path = path;
        internal readonly string Name = name;
        internal readonly List<(long Start, long End)> Runs = [];
        internal double Last;
        internal bool Shared;
    }
    private readonly record struct Flush(int Disk, string Owner, long Remaining, double Time, ulong Irp);
    private readonly Dictionary<ulong, FileWrites> _files = new();
    private readonly Dictionary<(ulong File, int Thread), Flush> _active = new();
    private readonly Dictionary<ulong, (ulong File, int Thread)> _irps = new();
    private int _runs;
    private double _nextSweep;

    internal void Forget(ulong file)
    {
        if (_files.Remove(file, out var f)) _runs -= f.Runs.Count;
    }

    internal void Reset()
    {
        _files.Clear();
        _active.Clear();
        _irps.Clear();
        _runs = 0;
    }

    internal void Record(ulong file, int path, int disk, string name, long start, long size, double now)
    {
        if (file == 0) return;
        if (now >= _nextSweep)
        {
            _nextSweep = now + 5000;
            foreach (var entry in _files)
                if (now - entry.Value.Last > MaxAge) Forget(entry.Key);
            foreach (var entry in _active)
                if (now - entry.Value.Time > MaxIoLatency) End(entry.Value.Irp);
        }
        if (disk < 0 || start < 0 || size <= 0 || start > long.MaxValue - size ||
            name is "System" or "未知进程") { Forget(file); return; }
        if (_files.TryGetValue(file, out var f) &&
            (f.Path != path || f.Disk != disk || now - f.Last > MaxAge))
        {
            Forget(file);
            f = null;
        }
        if (f == null)
        {
            if (_files.Count >= MaxFiles) return;
            _files[file] = f = new(disk, name, path);
        }
        f.Last = now;
        if (f.Shared) return;
        if (!StringComparer.OrdinalIgnoreCase.Equals(name, f.Name) || f.Runs.Count >= MaxRanges || _runs >= MaxRuns)
        {
            // 同一文件有多个未落盘的写入者时，保守地放弃归属。
            f.Shared = true;
            _runs -= f.Runs.Count;
            f.Runs.Clear();
            return;
        }
        long end = start + size;
        int i = f.Runs.Count;
        while (i > 0 && f.Runs[i-1].End >= start) i--;
        while (i < f.Runs.Count && f.Runs[i].Start <= end)
        {
            start = Math.Min(start, f.Runs[i].Start);
            end = Math.Max(end, f.Runs[i].End);
            f.Runs.RemoveAt(i);
            _runs--;
        }
        f.Runs.Insert(i, (start, end));
        _runs++;
    }

    // 分页请求给出文件偏移，物理事件给出磁盘偏移。两者不能直接比较。
    // 按文件、发起线程和请求生命周期关联，允许一次回写被拆成多个物理传输。
    internal void Begin(ulong file, int path, int thread, ulong irp, long start, long size, double now)
    {
        var key = (file, thread);
        End(irp);
        bool overlap = _active.TryGetValue(key, out var older);
        if (overlap) End(older.Irp);
        if (!_files.TryGetValue(file, out var f) || f.Shared) return;
        if (start < 0 || size <= 0 || start > long.MaxValue - size || now < f.Last ||
            now - f.Last > MaxAge || (path != 0 && path != f.Path))
        { Forget(file); return; }
        long end = start + size;
        int i = 0;
        while (i < f.Runs.Count && f.Runs[i].End <= start) i++;
        if (i == f.Runs.Count || f.Runs[i].Start >= end) return;
        var run = f.Runs[i];
        bool covered = run.Start <= start && run.End >= end;
        // 文件尾部或未对齐的回写可能超出已知区间。只消耗重叠部分，保留其余有效区间。
        while (i < f.Runs.Count && f.Runs[i].Start < end)
        {
            run = f.Runs[i];
            f.Runs.RemoveAt(i);
            _runs--;
            if (run.Start < start) { f.Runs.Insert(i++, (run.Start, start)); _runs++; }
            if (run.End > end) { f.Runs.Insert(i, (end, run.End)); _runs++; break; }
        }
        if (f.Runs.Count == 0) Forget(file);
        if (_runs > MaxRuns || f.Runs.Count > MaxRanges) Forget(file);
        if (!covered || overlap || thread <= 0 || irp == 0 || _active.Count >= 8192) return;
        _active[key] = new(f.Disk, f.Name, size, now, irp);
        _irps[irp] = key;
    }

    internal void End(ulong irp)
    {
        if (_irps.Remove(irp, out var key)) _active.Remove(key);
    }

    internal string Consume(ulong file, int thread, int disk, long size, double now)
    {
        var key = (file, thread);
        if (!_active.TryGetValue(key, out var op)) return null;
        bool match = disk == op.Disk && now >= op.Time && now - op.Time <= MaxIoLatency &&
            size > 0 && size <= op.Remaining;
        if (!match || size == op.Remaining) End(op.Irp);
        else _active[key] = op with { Remaining = op.Remaining - size };
        return match ? op.Owner : null;
    }
}
