using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using Flags = Microsoft.Diagnostics.Tracing.Parsers.KernelTraceEventParser.Keywords;

namespace SsdMonitor;

internal enum IoLayer { File, Disk }
internal readonly record struct IoKey(long Minute, int Disk, IoLayer Layer, string Name);
internal sealed class IoAmount
{
    public long Read { get; set; }
    public long Write { get; set; }
    public long Reads { get; set; }
    public long Writes { get; set; }
    public long CachedWrite { get; set; }
}
internal record IoItem(IoKey Key, IoAmount Amount);
internal record IoBatch(List<IoItem> Items, long Lost, string Error = null);

internal sealed class IoTrace : IDisposable
{
    private readonly record struct Request(IoKey Key, bool Write, long Size, ulong File, int PathHash, long Offset);
    private readonly Dictionary<ulong, Request> _requests = new();
    private readonly WriteBackTracker _cache = new();
    private readonly FileOriginTracker _origins = new();
    private volatile bool _resetOrigins;
    private readonly object _gate = new();
    private Dictionary<IoKey, IoAmount> _pending = new();
    private readonly Dictionary<int, string> _names = new();
    private readonly Dictionary<int, int> _threads = new();
    private readonly TraceEventSession _session;
    private readonly Task _reader;
    private volatile string _error;
    private long _lost, _skipped;
    private VolumeMap _volumes = new();
    private bool _stopped;

    internal IoTrace()
    {
        _session = new TraceEventSession("SsdMonitor.IO." + Environment.ProcessId) { StopOnDispose = true };
        try
        {
            _session.EnableKernelProvider(Flags.Process | Flags.Thread | Flags.DiskIO | Flags.DiskFileIO |
                Flags.FileIO | Flags.FileIOInit);
            var parser = _session.Source.Kernel;
            parser.ProcessStart += Track;
            parser.ProcessDCStart += Track;
            parser.ProcessStop += e => _names.Remove(e.ProcessID);
            parser.ThreadStart += e => _threads[e.ThreadID] = e.ProcessID;
            parser.ThreadDCStart += e => _threads[e.ThreadID] = e.ProcessID;
            parser.ThreadStop += e => _threads.Remove(e.ThreadID);
            parser.DiskIORead += e => Disk(e, false);
            parser.DiskIOWrite += e => Disk(e, true);
            parser.FileIOFileDelete += e => _cache.Forget(e.FileKey);
            parser.FileIOCreate += e =>
            {
                ResetIfLost();
                int pid = ProcessId(e.ProcessID, e.ThreadID);
                _origins.Open(e.FileObject, e.IrpPtr, pid, _names.GetValueOrDefault(pid),
                    PathHash(e.FileName), e.TimeStampRelativeMSec);
            };
            parser.FileIOCleanup += e => _origins.Close(e.FileObject);
            parser.FileIOClose += e => _origins.Close(e.FileObject);
            parser.FileIOOperationEnd += e =>
            {
                _origins.Complete(e.IrpPtr, (int)e.NtStatus >= 0);
                _cache.End(e.IrpPtr);
                if (_requests.Remove(e.IrpPtr, out var request) && (int)e.NtStatus >= 0)
                {
                    Add(request.Key, request.Write, request.Size);
                    if (request.Write)
                        _cache.Record(request.File, request.PathHash, request.Key.Disk, request.Key.Name,
                            request.Offset, request.Size, e.TimeStampRelativeMSec);
                }
            };
            parser.FileIORead += e => FileRequest(e, false);
            parser.FileIOWrite += e => FileRequest(e, true);
            foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    _names[p.Id] = p.ProcessName + ".exe";
                    foreach (ProcessThread t in p.Threads) _threads[t.Id] = p.Id;
                }
                catch { }
            }
            _reader = Task.Factory.StartNew(() =>
            {
                try { _session.Source.Process(); }
                catch (Exception e) { _error = e.Message; }
                _error ??= "Windows 事件会话已停止";
            }, TaskCreationOptions.LongRunning);
        }
        catch { _session.Dispose(); throw; }
    }

    private void Track(ProcessTraceData e)
    {
        var name = Path.GetFileName(e.ImageFileName);
        if (!string.IsNullOrEmpty(name)) _names[e.ProcessID] = name;
        else _names.Remove(e.ProcessID);
    }

    private void Disk(DiskIOTraceData e, bool write)
    {
        ResetIfLost();
        var key = Key(e.TimeStamp, e.DiskNumber, IoLayer.Disk, e.ProcessID, e.ThreadID);
        bool paging = ((int)e.IrpFlags & 2) != 0;
        string owner = write && paging
            ? _cache.Consume(e.FileKey, e.ThreadID, e.DiskNumber, (uint)e.TransferSize, e.TimeStampRelativeMSec)
            : _origins.Transfer(e.FileKey, e.ThreadID, write, paging, e.DiskNumber, (uint)e.TransferSize, e.TimeStampRelativeMSec);
        bool attributed = owner != null && key.Name == "System";
        if (attributed) key = key with { Name = owner };
        Add(key, write, (uint)e.TransferSize, attributed && write && paging);
    }

    private void FileRequest(FileIOReadWriteTraceData e, bool write)
    {
        ResetIfLost();
        bool paging = (e.IoFlags & 2) != 0;
        if (paging && write)
        {
            _cache.Begin(e.FileKey, PathHash(e.FileName), e.ThreadID, e.IrpPtr,
                e.Offset, (uint)e.IoSize, e.TimeStampRelativeMSec);
            return;
        }
        var path = e.FileName;
        int disk = Volatile.Read(ref _volumes).Resolve(path);
        if (disk == -2) return;
        // 同一个请求可能先尝试 Fast I/O，失败后转普通 I/O。只累计有成功完成事件的请求。
        if (_requests.Count >= 65536)
        {
            lock (_gate) _skipped += _requests.Count;
            _requests.Clear();
            _cache.Reset();
            _origins.Clear();
        }
        int pid = ProcessId(e.ProcessID, e.ThreadID);
        int hash = PathHash(path);
        string owner = _origins.Resolve(e.FileObject, e.FileKey, pid, hash, e.TimeStampRelativeMSec, paging);
        if (pid == 4 && (paging || (e.IoFlags & 1) != 0))
            _origins.BeginTransfer(e.FileKey, e.ThreadID, e.IrpPtr, write, paging,
                disk, owner, (uint)e.IoSize, e.TimeStampRelativeMSec);
        if (paging) return;
        var key = Key(e.TimeStamp, disk, IoLayer.File, pid, e.ThreadID);
        if (owner != null) key = key with { Name = owner };
        _requests[e.IrpPtr] = new(key, write, (uint)e.IoSize,
            write && (e.IoFlags & 1) == 0 ? e.FileKey : 0, hash, e.Offset);
    }

    private void ResetIfLost()
    {
        if (!_resetOrigins) return;
        _resetOrigins = false;
        _origins.Clear();
        _cache.Reset();
        _requests.Clear();
    }

    private int ProcessId(int pid, int tid) => pid > 0 ? pid : _threads.GetValueOrDefault(tid);

    private static int PathHash(string path) => string.IsNullOrEmpty(path) ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(path);

    private IoKey Key(DateTime time, int disk, IoLayer layer, int pid, int tid)
    {
        pid = ProcessId(pid, tid);
        string name = pid == 4 ? "System" : _names.GetValueOrDefault(pid, "未知进程");
        return new IoKey(time.Ticks / TimeSpan.TicksPerMinute, disk, layer, name);
    }

    private void Add(IoKey key, bool write, long bytes, bool attributed = false)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var a))
            {
                if (_pending.Count >= 40000) { _skipped++; return; }
                _pending[key] = a = new();
            }
            if (write) { a.Write += bytes; a.Writes++; }
            else { a.Read += bytes; a.Reads++; }
            if (attributed) a.CachedWrite += bytes;
        }
    }

    internal IoBatch Drain(bool finish = false)
    {
        long lost = _lost;
        try { lost = _session.EventsLost; } catch { }
        if (lost > _lost) _resetOrigins = true;
        string error = _error;
        if (finish)
        {
            try { _session.Flush(); } catch { }
            Dispose();
        }
        else Volatile.Write(ref _volumes, new VolumeMap());
        Dictionary<IoKey, IoAmount> buffer;
        long delta;
        lock (_gate)
        {
            buffer = _pending;
            _pending = new();
            delta = Math.Max(0, lost - _lost) + _skipped;
            _skipped = 0;
            _lost = lost;
        }
        return new(buffer.Select(kv => new IoItem(kv.Key, kv.Value)).ToList(), delta, error);
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _session.Dispose();
        _reader.Wait(3000);
    }

    // 仅在内存中将卷映射至物理磁盘。跨盘卷无法可靠拆分，保留为未定位。
    private sealed class VolumeMap
    {
        private readonly int[] _letters = Enumerable.Repeat(-1, 26).ToArray();
        private readonly List<(string Prefix, int Disk)> _paths = new();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint QueryDosDevice(string name, StringBuilder output, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string path, uint access, uint share,
            nint security, uint disposition, uint flags, nint template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code,
            nint input, int inSize, [Out] byte[] output, int outSize, out int count, nint overlapped);

        internal VolumeMap()
        {
            foreach (var drive in Environment.GetLogicalDrives())
            {
                int n = drive[0] - 'A';
                if (n < 0 || n >= 26) continue;
                try
                {
                    string label = drive[..2];
                    var path = new StringBuilder(1024);
                    if (QueryDosDevice(label, path, path.Capacity) == 0) continue;
                    string prefix = path.ToString();
                    if (!prefix.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                    { _letters[n] = -2; continue; }
                    using var h = CreateFile(@"\\.\" + label, 0, 7, 0, 3, 0, 0);
                    byte[] ext = new byte[4096];
                    if (h.IsInvalid || !DeviceIoControl(h, 0x560000, 0, 0, ext, ext.Length, out int count, 0) ||
                        count < 32 || BitConverter.ToInt32(ext) != 1) continue;
                    _letters[n] = BitConverter.ToInt32(ext, 8);
                    _paths.Add((prefix + "\\", _letters[n]));
                }
                catch { }
            }
        }

        internal int Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            if (path.Length > 1 && path[1] == ':')
            {
                int i = char.ToUpperInvariant(path[0]) - 'A';
                return i is >= 0 and < 26 ? _letters[i] : -1;
            }
            foreach (var item in _paths)
                if (path.StartsWith(item.Prefix, StringComparison.OrdinalIgnoreCase)) return item.Disk;
            return path.StartsWith(@"\\") || path.StartsWith(@"\Device\NamedPipe", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase) ? -2 : -1;
        }
    }
}
