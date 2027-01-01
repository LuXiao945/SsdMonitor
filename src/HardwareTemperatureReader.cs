using System.Runtime.InteropServices;

namespace SsdMonitor;

/// <summary>直接读取本机传感器。驱动未提供的温度留空。</summary>
internal static class HardwareTemperatureReader
{
    public static (double? CpuC, double? GpuC) Read() => (CpuTemperatureReader.Read(), ReadGpu());

    // Windows SDK d3dkmthk.h：D3DKMT_ENUMADAPTERS 内嵌 16 个 D3DKMT_ADAPTERINFO。
    private const int MaxAdapters = 16;
    private const uint AdapterPerfData = 62; // KMTQAITYPE_ADAPTERPERFDATA

    [StructLayout(LayoutKind.Sequential)]
    private struct Adapter
    {
        public uint Handle, LuidLow, LuidHigh, SourceCount, PreciseRegions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterList
    {
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxAdapters)]
        public Adapter[] Items;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterQuery
    {
        public uint Handle, Type;
        public nint Data;
        public uint Size;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters(ref AdapterList list);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref AdapterQuery query);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref uint handle);

    private static double? ReadGpu()
    {
        // WDDM 2.4 开始提供 D3DKMT_ADAPTER_PERFDATA。首字段物理适配器索引默认 0。
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)) return null;
        var adapters = new AdapterList { Count = MaxAdapters, Items = new Adapter[MaxAdapters] };
        var data = new byte[64];
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            if (D3DKMTEnumAdapters(ref adapters) != 0) return null;
            double? hottest = null;
            for (int i = 0; i < adapters.Count && i < adapters.Items.Length; i++)
            {
                Array.Clear(data);
                var query = new AdapterQuery
                {
                    Handle = adapters.Items[i].Handle, Type = AdapterPerfData,
                    Data = pin.AddrOfPinnedObject(), Size = (uint)data.Length,
                };
                if (D3DKMTQueryAdapterInfo(ref query) != 0) continue;
                // Temperature 字段位于偏移 56，以 0.1°C 为单位。无读数的适配器通常返回 0。
                uint temperature = BitConverter.ToUInt32(data, 56);
                if (temperature is > 0 and <= 1500)
                    hottest = Math.Max(hottest ?? 0, temperature / 10.0);
            }
            return hottest;
        }
        catch (Exception) { return null; }
        finally
        {
            pin.Free();
            foreach (var adapter in adapters.Items)
            {
                uint handle = adapter.Handle;
                if (handle == 0) continue;
                try { D3DKMTCloseAdapter(ref handle); }
                catch (EntryPointNotFoundException) { break; }
            }
        }
    }
}
