using System.Management;

namespace SsdMonitor;

/// <summary>枚举物理硬盘(WMI)并读取 SATA 盘 SMART 属性</summary>
public static class DiskEnumerator
{
    /// <summary>枚举所有物理硬盘。索引从 MSFT_PhysicalDisk.DeviceId 得到，PNP 路径从 Win32_DiskDrive 按索引关联</summary>
    public static List<DiskInfo> Enumerate()
    {
        var disks = new List<DiskInfo>();
        try
        {
            using (var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    try
                    {
                        string devId = (string)mo["DeviceId"];
                        int index = -1;
                        if (int.TryParse(devId?.Trim(), out int parsed)) index = parsed;
                        if (index < 0 && devId != null)
                        {
                            var m = System.Text.RegularExpressions.Regex.Match(devId, @"(\d+)\s*$");
                            if (m.Success) index = int.Parse(m.Groups[1].Value);
                        }
                        disks.Add(new DiskInfo
                        {
                            DriveIndex = index,
                            CapacityBytes = Convert.ToUInt64(mo["Size"]),
                            Model = ((string)mo["FriendlyName"] ?? "").Trim(),
                            Serial = CanonicalSerial((string)mo["SerialNumber"]),
                            MediaType = Convert.ToInt32(mo["MediaType"]),
                            BusType = Convert.ToInt32(mo["BusType"]),
                            DevicePath = index >= 0 ? $"\\\\.\\PhysicalDrive{index}" : "",
                        });
                    }
                    catch { }
                }
            }

            // Win32_DiskDrive 提供 PNPDeviceID(用于与 MSStorageDriver_ATAPISmartData 实例匹配)
            var pnpByIndex = new Dictionary<int, string>();
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive");
                foreach (ManagementObject mo in searcher.Get())
                {
                    try
                    {
                        int index = Convert.ToInt32(mo["Index"]);
                        pnpByIndex[index] = (string)mo["PNPDeviceID"];
                    }
                    catch { }
                }
            }
            catch { }
            foreach (var d in disks)
                if (pnpByIndex.TryGetValue(d.DriveIndex, out string pnp))
                    d.PnpId = pnp ?? "";
        }
        catch (Exception ex)
        {
            AppLog.Post("枚举硬盘失败: " + ex.Message);
        }

        // NVMe: 用 Identify Controller 的真实序列号(SN)作为标识，与 CrystalDiskInfo 等工具一致；
        // 读取失败则回退为 Windows WMI 返回的 SerialNumber(NGUID/EUI-64)。
        foreach (var d in disks)
        {
            d.LegacySerial = d.Serial;
            if (d.MediaType == 0 && d.BusType == 11 && NativeMethods.HasSeekPenalty(d.DevicePath))
                d.MediaType = 3;
            if (d.IsNvme && !string.IsNullOrEmpty(d.DevicePath) &&
                NativeMethods.ReadNvmeSerial(d.DevicePath, out string realSn))
            {
                d.Serial = realSn;
            }
        }
        return disks;
    }

    /// <summary>
    /// 读取所有 SATA 盘的 SMART 属性(键: PNP 后缀 → 属性ID → raw48值)
    /// </summary>
    public static Dictionary<string, Dictionary<int, ulong>> ReadSataSmartAttributes()
    {
        var result = new Dictionary<string, Dictionary<int, ulong>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi", "SELECT * FROM MSStorageDriver_ATAPISmartData");
            foreach (ManagementObject mo in searcher.Get())
            {
                try
                {
                    string inst = (string)mo["InstanceName"];
                    byte[] vs = (byte[])mo["VendorSpecific"];
                    if (string.IsNullOrEmpty(inst) || vs == null || vs.Length < 362) continue;
                    string key = PnpSuffix(inst);
                    if (key.Length == 0) continue;

                    var attrs = new Dictionary<int, ulong>();
                    for (int i = 0; i < 30; i++)
                    {
                        int off = 2 + i * 12;
                        int id = vs[off];
                        if (id == 0) continue;
                        attrs[id] = Raw48(vs, off);
                    }
                    result[key] = attrs;
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("读取 SATA SMART 失败: " + ex.Message);
        }
        return result;
    }

    internal static ulong Raw48(byte[] data, int offset)
    {
        ulong value = 0;
        for (int k = 5; k >= 0; k--) value = (value << 8) | data[offset + 5 + k];
        return value;
    }

    /// <summary>从 InstanceName/PNPDeviceID 提取 "\4&xxxx&0&000000" 后缀用于匹配</summary>
    public static string PnpSuffix(string pnp)
    {
        if (string.IsNullOrEmpty(pnp)) return "";
        int i = pnp.LastIndexOf('\\');
        string suffix = i >= 0 ? pnp.Substring(i + 1) : pnp;
        // InstanceName 可能带 "_0" 结尾
        if (suffix.EndsWith("_0", StringComparison.OrdinalIgnoreCase))
            suffix = suffix.Substring(0, suffix.Length - 2);
        return suffix;
    }

    /// <summary>规范序列号：去首尾空白和尾部点(Windows 对 NVMe 序列号的显示习惯)</summary>
    public static string CanonicalSerial(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return "";
        string s = serial.Trim();
        while (s.EndsWith(".") || s.EndsWith(" ")) s = s.Substring(0, s.Length - 1);
        return s.Trim();
    }

    /// <summary>物理盘号 → 盘符（有多个盘符时取字母最靠前的那个，如 C 和 D 取 C）</summary>
    public static Dictionary<int, string> GetDriveLettersByDiskIndex()
    {
        var map = new Dictionary<int, string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_Partition");
            foreach (ManagementObject mo in searcher.Get())
            {
                try
                {
                    int disk = Convert.ToInt32(mo["DiskNumber"]);
                    object letterObj = mo["DriveLetter"];
                    if (letterObj == null) continue;
                    string letter;
                    if (letterObj is char ch)
                    {
                        letter = ch.ToString();
                    }
                    else
                    {
                        letter = letterObj.ToString().Trim();
                        // COM WMI 可能返回数字(ASCII 码)或带引号的字符
                        if (int.TryParse(letter, out int code) && code > 0 && code < 256)
                            letter = ((char)code).ToString();
                    }
                    letter = letter.Trim().ToUpperInvariant();
                    if (letter.Length != 1 || letter[0] < 'A' || letter[0] > 'Z') continue;
                    if (!map.TryGetValue(disk, out string cur) ||
                        string.CompareOrdinal(letter, cur) < 0)
                        map[disk] = letter;
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("获取盘符失败: " + ex.Message);
        }
        return map;
    }
}
