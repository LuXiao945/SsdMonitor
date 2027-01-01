using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SsdMonitor;

/// <summary>直接读取 Windows PDH 多实例计数器，查询拥有计数器句柄。</summary>
internal sealed class PdhQuery : IDisposable
{
    public delegate void VisitCounter(ReadOnlySpan<char> name, double value);
    private const uint PdhFmtDouble = 0x200;
    private const uint PdhMoreData = 0x800007D2;
    private const int MaxBufferBytes = 16 * 1024 * 1024;

    private readonly QueryHandle _query;
    private readonly nint _counter;

    private PdhQuery(QueryHandle query, nint counter)
    {
        _query = query;
        _counter = counter;
    }

    public static PdhQuery Start(string path)
    {
        QueryHandle query = null;
        try
        {
            if (PdhOpenQueryW(0, 0, out query) == 0 && !query.IsInvalid &&
                PdhAddEnglishCounterW(query, path, 0, out var counter) == 0 &&
                counter != 0 && PdhCollectQueryData(query) == 0)
                return new PdhQuery(query, counter);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // 系统缺少 PDH 支持时不影响其他指标的记录。
        }
        query?.Dispose();
        return null;
    }

    public void Read(VisitCounter visit)
    {
        // 计数器句柄由查询拥有，读取数组期间不能关闭查询。
        lock (_query)
        {
            if (_query.IsClosed || PdhCollectQueryData(_query) != 0) return;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                uint bytes = 0;
                if (PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bytes, out _, 0) != PdhMoreData ||
                    bytes is 0 or > MaxBufferBytes) return;

                var buffer = ArrayPool<byte>.Shared.Rent((int)bytes);
                var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    nint address = pin.AddrOfPinnedObject();
                    uint capacity = bytes;
                    uint status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bytes, out uint count, address);
                    if (status == PdhMoreData) continue; // 实例集变化后重新向 PDH 查询所需长度
                    if (status != 0 || bytes > capacity || count == 0) return;
                    Parse(buffer.AsSpan(0, (int)bytes), address, count, visit);
                    return;
                }
                finally
                {
                    pin.Free();
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    private static void Parse(ReadOnlySpan<byte> buffer, nint address, uint count, VisitCounter visit)
    {
        var items = MemoryMarshal.Cast<byte, CounterItem>(buffer);
        if (count > items.Length) return;
        foreach (ref readonly var item in items[..(int)count])
        {
            double value = item.Value.Number;
            if (item.Value.Status is not (0 or 1) || !double.IsFinite(value) || value < 0) continue;

            // 名称字符串跟在结构数组后面，不能让回调访问后续实例的名称。
            nuint offset = (nuint)(item.Name - address);
            if (offset >= (nuint)buffer.Length || offset % 2 != 0) continue;
            var name = MemoryMarshal.Cast<byte, char>(buffer[(int)offset..]);
            int end = name.IndexOf('\0');
            if (end > 0) visit(name[..end], value);
        }
    }

    public Dictionary<int, double> ReadGpuEngines()
    {
        var result = new Dictionary<int, double>();
        Read((name, value) =>
        {
            if (!name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return;
            var suffix = name.Slice(4, Math.Min(11, name.Length - 4));
            int end = suffix.IndexOf('_');
            if (end <= 0 || !int.TryParse(suffix[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                || pid <= 0) return;
            if (!result.TryGetValue(pid, out double previous) || value > previous)
                result[pid] = Math.Min(value, 100);
        });
        return result.Count == 0 ? null : result;
    }

    public void Dispose()
    {
        lock (_query) _query.Dispose();
    }

    private sealed class QueryHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public QueryHandle() : base(true) { }
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public CounterValue Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Number;
    }

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(nint source, nuint userData, out QueryHandle query);

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(QueryHandle query, string path, nuint userData, out nint counter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(QueryHandle query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bytes,
        out uint count, nint buffer);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(nint query);
}
