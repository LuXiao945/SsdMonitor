namespace SsdMonitor;

// 复制时，系统工作线程可在应用打开的目标文件对象上发出非分页写入。
// 只按本次打开实例关联，不按路径、体积或读写时间相近推测来源。ETW 消费线程独占。
internal sealed class FileOriginTracker
{
    private const int Limit = 32768;
    private const double IdleMs = 120000;
    private sealed class Origin(int pid, string name, int hash, ulong irp, double time)
    {
        internal readonly int Pid = pid, Hash = hash;
        internal readonly string Name = name;
        internal ulong Pending = irp, FileKey;
        internal double Last = time;
    }

    private readonly Dictionary<ulong, Origin> _open = new();
    private readonly Dictionary<ulong, ulong> _pending = new();
    private readonly record struct StreamKey(ulong File, int Thread, bool Write, bool Paging);
    private sealed class Transfers(string name, int disk, double now)
    {
        internal string Name = name;
        internal readonly int Disk = disk;
        internal double Last = now;
        internal int Active;
        internal long Remaining;
    }
    private readonly Dictionary<StreamKey, Transfers> _streams = new();
    private readonly Dictionary<ulong, StreamKey> _inFlight = new();
    private double _nextSweep;

    internal void Clear()
    {
        _open.Clear();
        _pending.Clear();
        _streams.Clear();
        _inFlight.Clear();
    }

    internal void Close(ulong obj)
    {
        if (_open.Remove(obj, out var origin) && origin.Pending != 0)
            _pending.Remove(origin.Pending);
    }

    internal void Open(ulong obj, ulong irp, int pid, string name, int pathHash, double now)
    {
        Close(obj);
        if (_pending.Remove(irp, out var previous)) Close(previous);
        if (obj == 0 || irp == 0 || pid <= 4 || pathHash == 0 || name is null or "未知进程" or "System") return;
        if (now >= _nextSweep)
        {
            _nextSweep = now + 10000;
            foreach (var entry in _open)
                if (now - entry.Value.Last > IdleMs) Close(entry.Key);
        }
        if (_open.Count >= Limit) return;
        _open[obj] = new(pid, name, pathHash, irp, now);
        _pending[irp] = obj;
    }

    internal void Complete(ulong irp, bool success)
    {
        EndTransfer(irp);
        if (!_pending.Remove(irp, out var obj)) return;
        if (success) _open[obj].Pending = 0;
        else Close(obj);
    }

    internal string Resolve(ulong obj, ulong fileKey, int pid, int pathHash, double now, bool paging = false)
    {
        if (!_open.TryGetValue(obj, out var o) || o.Pending != 0 || fileKey == 0) return null;
        if (paging && o.FileKey == 0) return null;
        if (now < o.Last || now - o.Last > IdleMs || (pid != 4 && pid != o.Pid) ||
            (o.FileKey != 0 && o.FileKey != fileKey) || (pathHash != 0 && pathHash != o.Hash))
        {
            // 句柄被共享、文件已换名或标识复用，不能再安全归属。
            Close(obj);
            return null;
        }
        o.FileKey = fileKey;
        o.Last = now;
        return pid == 4 ? o.Name : null;
    }

    // 预读和无缓冲复制可同时有多个未完成请求。物理传输可能拆分、乱序完成，
    // 在同文件、线程和方向内只分配一次，混入不同来源时整组放弃推断。
    internal void BeginTransfer(ulong file, int thread, ulong irp, bool write, bool paging,
        int disk, string owner, long size, double now)
    {
        EndTransfer(irp);
        if (file == 0 || thread <= 0 || irp == 0 || size <= 0) return;
        var stream = new StreamKey(file, thread, write, paging);
        if (_inFlight.Count >= Limit) { _streams.Clear(); _inFlight.Clear(); return; }
        if (!_streams.TryGetValue(stream, out var group))
        {
            if (disk < 0) return;
            _streams[stream] = group = new(owner, disk, now);
        }
        if (group.Name != owner || group.Disk != disk || now - group.Last > 10000) group.Name = null;
        group.Last = now;
        _inFlight[irp] = stream;
        group.Active++;
        group.Remaining += size;
    }

    private void EndTransfer(ulong irp)
    {
        if (_inFlight.Remove(irp, out var stream) && --_streams[stream].Active == 0)
            _streams.Remove(stream);
    }

    internal string Transfer(ulong file, int thread, bool write, bool paging, int disk, long size, double now)
    {
        if (!_streams.TryGetValue(new(file, thread, write, paging), out var group)) return null;
        if (group.Disk != disk || size <= 0 || size > group.Remaining || now < group.Last ||
            now - group.Last > 10000) group.Name = null;
        group.Remaining -= size;
        return group.Name;
    }
}
