namespace SsdMonitor;

/// <summary>SMART 采样：NVMe 走 IOCTL，SATA 走 WMI 属性</summary>
public static class SmartReader
{
    public static SmartSample Read(DiskInfo disk, Dictionary<string, Dictionary<int, ulong>> sataAttrs)
    {
        var sample = new SmartSample { Time = DateTime.Now };
        if (disk.IsNvme)
        {
            if (string.IsNullOrEmpty(disk.DevicePath))
            {
                sample.Error = "未知设备路径";
                return sample;
            }
            if (NativeMethods.ReadNvmeHealthLog(disk.DevicePath,
                out double readBytes, out double writeBytes, out int? tempC, out string error))
            {
                sample.ReadBytes = readBytes;
                sample.WriteBytes = writeBytes;
                sample.TempC = tempC;
            }
            else
            {
                sample.Error = error;
            }
            return sample;
        }

        // SATA: 通过 PNP 后缀匹配 WMI SMART 属性
        string key = DiskEnumerator.PnpSuffix(disk.PnpId);
        if (key.Length == 0 || sataAttrs == null || !sataAttrs.TryGetValue(key, out var attrs))
        {
            sample.Error = "未找到该盘的 SMART 数据";
            return sample;
        }

        // 属性 241 = Total LBAs Written, 242 = Total LBAs Read (部分盘用 246/247)
        ulong lbaWritten = GetAttr(attrs, 241, 246);
        ulong lbaRead = GetAttr(attrs, 242, 247);
        bool hasW = HasAttr(attrs, 241) || HasAttr(attrs, 246);
        bool hasR = HasAttr(attrs, 242) || HasAttr(attrs, 247);
        sample.WriteBytes = hasW ? lbaWritten * 512.0 : null;
        sample.ReadBytes = hasR ? lbaRead * 512.0 : null;

        // 温度: 属性 194/190，raw 低字节(部分盘在第2字节)
        sample.TempC = ReadTemperature(attrs);

        if (sample.TempC == null && sample.ReadBytes == null && sample.WriteBytes == null)
            sample.Error = "该盘未提供读写量与温度属性";
        return sample;
    }

    private static ulong GetAttr(Dictionary<int, ulong> attrs, int id1, int id2)
        => attrs.TryGetValue(id1, out ulong v) ? v : (attrs.TryGetValue(id2, out v) ? v : 0);

    private static bool HasAttr(Dictionary<int, ulong> attrs, int id) => attrs.ContainsKey(id);

    internal static int? ReadTemperature(Dictionary<int, ulong> attrs)
    {
        foreach (int id in new[] { 194, 190 })
        {
            if (!attrs.TryGetValue(id, out ulong raw)) continue;
            int t0 = (int)(raw & 0xFF);
            int t1 = (int)((raw >> 8) & 0xFF);
            if (t0 >= 1 && t0 <= 200) return t0;
            if (t1 >= 1 && t1 <= 200) return t1;
        }
        return null;
    }
}
