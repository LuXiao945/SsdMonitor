using System.Management;
using System.Numerics;

namespace SsdMonitor;

internal record SmartRow(string Name, string Value, string Raw, string Id, string Worst = "", string Threshold = "",
    int? NvmeOffset = null)
{
    public string IdTip => NvmeOffset is int offset
        ? $"NVMe 健康日志 02h · 起始字节 {offset}（0x{offset:X2}）" : $"ATA 属性 0x{Id}";
    public string RawTip => NvmeOffset.HasValue ? Raw : $"十进制  {Convert.ToUInt64(Raw, 16)}";
    public bool InspectSectorCount => !NvmeOffset.HasValue && (Id is "05" or "C5" or "C6") && Raw != "000000000000";
}

internal record SmartDetails(List<SmartRow> Rows, int? Temp, string Status, bool? Warning)
{
    public DateTime Time { get; } = DateTime.Now;
    public static SmartDetails Failed(string message) => new([], null, message, null);

    // 主轴起转时间、起转重试和磁头加载计数同时存在时，补充 SATA 盘的显示标签。
    // 推断结果只用于展示，不改变系统给出的盘型或记录资格。
    internal string TypeFor(DiskInfo disk) =>
        disk.MediaType == 0 && disk.BusType == 11 &&
        Rows.Any(r => r.Id == "03" && r.Raw != "000000000000") &&
        Rows.Any(r => r.Id == "0A") && Rows.Any(r => r.Id == "C1")
            ? "HDD 机械硬盘（推断）" : disk.TypeText;

    internal static SmartDetails Read(DiskInfo disk)
    {
        try
        {
            if (disk.IsNvme)
            {
                if (disk.DevicePath.Length == 0) return Failed("找不到设备路径");
                return NativeMethods.ReadNvmeHealthLog(disk.DevicePath, out _, out _, out int? temp, out string error, out var log)
                    ? Nvme(log, temp) : Failed(error);
            }

            if (string.IsNullOrWhiteSpace(disk.PnpId)) return Failed("无法匹配此硬盘的设备标识");
            byte[] data = null;
            foreach (var provider in new[] { "ATAPISmartData", "FailurePredictData" })
            {
                try { data = Query(disk, provider, "VendorSpecific") as byte[]; }
                catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidClass) { }
                if (data?.Length >= 362) break;
            }
            if (data?.Length is not >= 362) return Failed("控制器未提供此硬盘的 SMART 属性");
            // 阈值表和故障预测是独立的可选接口，缺失时仍显示原始属性。
            byte[] thresholds = null;
            bool? warning = null;
            try { thresholds = Query(disk, "FailurePredictThresholds", "VendorSpecific") as byte[]; } catch (ManagementException) { } catch (UnauthorizedAccessException) { }
            try { warning = Query(disk, "FailurePredictStatus", "PredictFailure") as bool?; } catch (ManagementException) { } catch (UnauthorizedAccessException) { }
            return Ata(data, thresholds, warning);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ManagementException { ErrorCode: ManagementStatus.AccessDenied })
        {
            return Failed("Windows 拒绝读取 SMART，请以管理员身份重试");
        }
        catch (Exception ex) { return Failed("读取失败 · " + ex.Message); }
    }

    private static object Query(DiskInfo disk, string provider, string field)
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", $"SELECT * FROM MSStorageDriver_{provider}");
        using var objects = searcher.Get();
        foreach (ManagementObject item in objects)
        using (item)
        {
            if (Matches(disk.PnpId, item["InstanceName"] as string) && item["Active"] is not false)
                return item[field];
        }
        return null;
    }

    internal static bool Matches(string pnp, string instance) => !string.IsNullOrEmpty(pnp) &&
        (string.Equals(instance, pnp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(instance, pnp + "_0", StringComparison.OrdinalIgnoreCase));

    internal static SmartDetails Ata(byte[] data, byte[] thresholds, bool? warning)
    {
        if (data?.Length is not >= 362) return Failed("SMART 属性表不完整");
        var limits = new Dictionary<int, byte>();
        if (thresholds?.Length >= 362)
            for (int i = 2; i < 362; i += 12)
                limits[thresholds[i]] = thresholds[i + 1];

        var rows = new List<SmartRow>();
        var raw = new Dictionary<int, ulong>();
        for (int i = 2; i < 362; i += 12)
        {
            int id = data[i];
            if (id == 0 || id == 255) continue;
            raw[id] = DiskEnumerator.Raw48(data, i);
            rows.Add(new(AttributeName(id), data[i + 3].ToString(), raw[id].ToString("X12"),
                id.ToString("X2"), data[i + 4].ToString(), limits.TryGetValue(id, out var limit) ? limit.ToString() : "—"));
        }
        if (rows.Count == 0) return Failed("未返回有效的 SMART 属性");
        return new(rows, SmartReader.ReadTemperature(raw),
            warning switch { true => "设备报告故障预警", false => "未报告故障预警", _ => "未提供故障预测" }, warning);
    }

    // ATA 属性含义由厂商定义。保留 ID 和完整原始值，未知项不换算单位。
    private static string AttributeName(int id) => id switch
    {
        1 => "读取错误率", 2 => "吞吐性能", 3 => "主轴起转时间", 4 => "启停次数",
        5 => "重映射扇区数", 7 => "寻道错误率", 8 => "寻道性能", 9 => "通电时间",
        10 => "起转重试次数", 11 => "校准重试次数", 12 => "通电次数",
        183 => "SATA 降速次数", 184 => "端到端错误", 187 => "已报告不可校正错误",
        188 => "命令超时", 189 => "高飞写入", 190 => "气流温度", 191 => "冲击错误率",
        192 => "断电磁头回收次数", 193 => "磁头加载 / 卸载次数", 194 => "硬盘温度",
        195 => "硬件 ECC 恢复", 196 => "重映射事件数", 197 => "待映射扇区数",
        198 => "离线不可校正扇区数", 199 => "接口 CRC 错误", 200 => "写入错误率",
        240 => "磁头飞行时间", 241 => "累计写入", 242 => "累计读取", _ => "厂商自定义属性"
    };

    // NVME_HEALTH_INFO_LOG，计数器按 128 位无符号小端数读取。
    internal static SmartDetails Nvme(byte[] log, int? temp)
    {
        if (log?.Length is not >= 512) return Failed("NVMe 健康日志不完整");
        var rows = new List<SmartRow>();
        string[] flags = ["备用空间不足", "温度越界", "可靠性下降", "只读模式", "易失性存储备份故障", "持久内存异常"];
        var warnings = flags.Where((_, bit) => (log[0] & (1 << bit)) != 0).ToList();
        if ((log[0] & 0xC0) != 0) warnings.Add("其他预警");
        // NVMe 日志按字节偏移定义字段。显示 ID 固定分配，与可选项是否存在无关。
        void Add(int id, int offset, string name, string value, string raw) =>
            rows.Add(new(name, value, raw, id.ToString("X2"), NvmeOffset: offset));
        Add(0x01, 0, "关键警告", log[0] == 0 ? "无" : string.Join("、", warnings), $"0x{log[0]:X2}");
        Add(0x02, 1, "综合温度", temp.HasValue ? $"{temp} °C" : "—", $"{BitConverter.ToUInt16(log, 1)} K");
        Add(0x03, 3, "可用备用空间", $"{log[3]}%", log[3].ToString());
        Add(0x04, 4, "备用空间阈值", $"{log[4]}%", log[4].ToString());
        Add(0x05, 5, "预估寿命已用", $"{log[5]}%", log[5].ToString());
        string[] names = ["主机累计读取", "主机累计写入", "主机读取命令", "主机写入命令", "控制器忙碌时间",
            "通电次数", "通电时间", "非正常关机", "介质与数据完整性错误", "错误日志条目"];
        for (int i = 0; i < names.Length; i++)
        {
            int offset = 32 + 16 * i;
            var count = new BigInteger(log.AsSpan(offset, 16), isUnsigned: true);
            string value = i switch
            {
                0 or 1 => $"{(double)count * 0.000512:N2} GB",
                4 => $"{count:N0} 分钟", 6 => $"{count:N0} 小时", _ => $"{count:N0} 次"
            };
            Add(0x06 + i, offset, names[i], value, count.ToString());
        }
        // 10、11 留给警告和临界温度累计时间。传感器 1 到 8 固定使用 12 到 19。
        for (int i = 0; i < 8; i++)
        {
            int offset = 200 + i * 2;
            int k = BitConverter.ToUInt16(log, offset);
            if (k is >= 200 and <= 500) Add(0x12 + i, offset, $"温度传感器 {i + 1}", $"{k - 273} °C", $"{k} K");
        }
        return new(rows, temp, log[0] == 0 ? "无关键警告" : "存在关键警告", log[0] != 0);
    }
}
