using System.Management;
using System.Text.RegularExpressions;

namespace SsdMonitor;

internal static class CpuTemperatureReader
{
    internal static TemperatureHost Host { get; } = new();
    internal const string CounterPath = @"\Thermal Zone Information(*)\High Precision Temperature";
    private static long _retryAfter;
    private static volatile string _status;
    public static string Status => _status ?? "等待首次 CPU 温度采样";

    // 固件可公开多个热区。通用 TZ00、主板、显卡等热区不能代表 CPU。
    internal static double? Decode(string name, uint tenthsKelvin)
    {
        if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name,
            @"(?:^|[\\.])(?:CPU[TZP]?|TCPU|PROC|CPKG|CPUTEMP)\d*(?:_\d+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        decimal c = tenthsKelvin / 10m - 273.15m;
        return c is > 0 and <= 125 ? (double)Math.Round(c, 1, MidpointRounding.AwayFromZero) : null;
    }

    public static double? Read()
    {
        var (temperature, status) = Host.Read();
        if (temperature == null)
        {
            temperature = ReadWindowsZone();
            status = temperature.HasValue ? "Windows 处理器热区温度" : $"{status}，Windows 未提供处理器热区读数";
        }
        if (_status != status)
        {
            _status = status;
            AppLog.Post("CPU 温度来源 · " + status);
        }
        return temperature;
    }

    private static double? ReadWindowsZone()
    {
        if (Environment.TickCount64 < _retryAfter) return null;
        double? value = null;
        try
        {
            using var zones = PdhQuery.Start(CounterPath);
            zones?.Read((name, raw) =>
            {
                if (Decode(name.ToString(), (uint)raw) is double c)
                    value = Math.Max(value ?? 0, c);
            });
        }
        catch (Exception) { /* 热区计数器不可用时再查询 ACPI。 */ }
        value ??= QueryAcpi();
        if (value == null) _retryAfter = Environment.TickCount64 + 60_000;
        return value;
    }

    private static double? QueryAcpi()
    {
        double? hottest = null;
        try
        {
            using var search = new ManagementObjectSearcher(@"root\WMI",
                "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            search.Options.Timeout = TimeSpan.FromSeconds(1);
            using var sensors = search.Get();
            foreach (ManagementObject sensor in sensors)
            {
                using (sensor)
                {
                    if (Decode(sensor["InstanceName"] as string, Convert.ToUInt32(sensor["CurrentTemperature"])) is double c)
                        hottest = Math.Max(hottest ?? 0, c);
                }
            }
        }
        catch (Exception) { /* 访问受限或系统没有温度提供程序，其他指标继续采集。 */ }
        return hottest;
    }
}
