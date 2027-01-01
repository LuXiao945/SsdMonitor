namespace SsdMonitor;

/// <summary>物理硬盘信息</summary>
public class DiskInfo
{
    public int DriveIndex { get; set; }
    public ulong CapacityBytes { get; set; }
    public string Model { get; set; } = "";
    /// <summary>用于区分硬盘的标识(真实序列号)：NVMe 为 Identify Controller 的 SN；读取失败时回退为 Windows 提供的 SerialNumber</summary>
    public string Serial { get; set; } = "";
    /// <summary>Windows WMI 返回的原始 SerialNumber(NVMe 为 NGUID/EUI-64)，仅用于旧数据迁移</summary>
    public string LegacySerial { get; set; } = "";
    public int MediaType { get; set; }   // MSFT_PhysicalDisk.MediaType: 3=HDD 4=SSD 5=SCM 0=Unspecified
    public int BusType { get; set; }     // 17=NVMe 11=SATA
    public string DevicePath { get; set; } = ""; // \\.\PhysicalDriveN
    public string PnpId { get; set; } = "";

    public bool IsSsd => MediaType == 4 || MediaType == 5;
    public bool IsNvme => BusType == 17;
    public string TypeText => IsNvme ? "NVMe SSD" : (IsSsd ? "SATA SSD" : (MediaType == 3 ? "HDD 机械硬盘" : BusType == 11 ? "SATA 硬盘" : "磁盘"));
    public string Capacity => CapacityBytes == 0 ? "—" : CapacityBytes >= 1_000_000_000_000
        ? $"{CapacityBytes / 1e12:0.##} TB" : $"{CapacityBytes / 1e9:0.#} GB";
    public string DisplayName => $"{Model}（{Serial}）";
}

/// <summary>一次 SMART 采样结果</summary>
public class SmartSample
{
    public DateTime Time { get; set; }
    public double? ReadBytes { get; set; }   // 历史总读取量(字节)
    public double? WriteBytes { get; set; }  // 历史总写入量(字节)
    public int? TempC { get; set; }
    public string Error { get; set; }
    public bool Ok => string.IsNullOrEmpty(Error);
}

/// <summary>整机各项占用最高的进程名。空字符串表示采样期间空闲，null 表示无法获取。</summary>
public sealed record ProcessLeaders(string Cpu, string Gpu, string Disk);

/// <summary>记录文件中的一条记录</summary>
public class RecordEntry
{
    public DateTime Time { get; set; }
    // 旧版记录不含这两项，绘图时再用当前采样间隔估算。
    public long? SessionId { get; set; }
    public double? IntervalSeconds { get; set; }
    public ProcessLeaders Leaders { get; set; } // 旧记录为 null
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public double? ReadBytes { get; set; }
    public double? WriteBytes { get; set; }
    public int? TempC { get; set; }
}

/// <summary>xlsx 表格中的一行(某硬盘某天汇总)</summary>
public class DayRow
{
    public DateTime Date { get; set; }
    public string Model { get; set; } = "";
    public string Serial { get; set; } = "";
    public double? StartWriteGb { get; set; }
    public double? StartReadGb { get; set; }
    public double? EndWriteGb { get; set; }
    public double? EndReadGb { get; set; }
    public double? DayWriteGb { get; set; }
    public double? DayReadGb { get; set; }
    public int? MaxTempC { get; set; }
    public int? MinTempC { get; set; }
}

/// <summary>程序设置(config.json)</summary>
public class AppSettings
{
    public List<string> SelectedSerials { get; set; } = new();
    /// <summary>通知区域温度图标的硬盘序列号，沿用旧版配置字段。</summary>
    public List<string> TaskbarSerials { get; set; } = new();
    public double IntervalValue { get; set; } = 30;
    public string IntervalUnit { get; set; } = "分钟";   // "秒" | "分钟"
    public string DataPath { get; set; } = "";
    public bool AutoStart { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool TrackIo { get; set; } = true;
    public double MinDailyWriteMb { get; set; } = 50;
    public string IgnoredUpdateVersion { get; set; } = "";
    public string BackgroundMode { get; set; } = "纯色"; // "纯色" | "图片"
    public string BackgroundColor { get; set; } = "#FF0C121E";
    public string BackgroundImage { get; set; } = "";

    /// <summary>记录间隔(秒)，最小 5 秒</summary>
    public double IntervalSeconds
    {
        get
        {
            double v = IntervalValue <= 0 ? 30 : IntervalValue;
            if (IntervalUnit == "秒") return Math.Max(5, v);
            return Math.Max(60, v * 60);
        }
    }
}
