using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SsdMonitor;

/// <summary>按天汇总并导出到当月 xlsx；启动时补写之前缺失的日期</summary>
public static class DailyExporter
{
    public const double GbDivisor = 1_000_000_000.0;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "未知";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c);
        string s = sb.ToString().Trim();
        while (s.EndsWith(".") || s.EndsWith(" ")) s = s.Substring(0, s.Length - 1);
        return s.Length == 0 ? "未知" : s;
    }

    public static string RecordsDir(string dataPath) => Path.Combine(dataPath, "records");

    public static string DayDir(string dataPath, DateTime d)
        => Path.Combine(RecordsDir(dataPath), d.ToString("yyyy-MM-dd"));

    public static string RecordFile(string dataPath, DateTime d, string serial)
        => Path.Combine(DayDir(dataPath, d), Sanitize(serial) + ".jsonl");

    public static string MarkerFile(string dataPath, DateTime d, string serial)
        => Path.Combine(DayDir(dataPath, d), "_exported_" + Sanitize(serial) + ".marker");

    public static string MonthFile(string dataPath, DateTime d, string model, string serial)
        => Path.Combine(dataPath, $"{d:yyyy-MM}_{Sanitize(model)}_{Sanitize(serial)}.xlsx");

    /// <summary>把某天某盘的数据汇总写入当月表格。返回导出信息；已导出/无数据返回 null</summary>
    public static string ExportDay(AppSettings settings, DiskInfo disk, DateTime date)
    {
        if (!disk.IsSsd) return null;
        string file = RecordFile(settings.DataPath, date, disk.Serial);
        if (!File.Exists(file)) return null;
        if (File.Exists(MarkerFile(settings.DataPath, date, disk.Serial))) return null;

        var entries = LoadRecords(file);
        if (entries.Count == 0) return null;

        var first = entries[0];
        var last = entries[entries.Count - 1];
        int? minTemp = null, maxTemp = null;
        foreach (var e in entries)
        {
            if (e.TempC == null) continue;
            if (minTemp == null || e.TempC < minTemp) minTemp = e.TempC;
            if (maxTemp == null || e.TempC > maxTemp) maxTemp = e.TempC;
        }

        var row = new DayRow
        {
            Date = date.Date,
            Model = disk.Model,
            Serial = disk.Serial,
            StartWriteGb = ToGb(first.WriteBytes),
            StartReadGb = ToGb(first.ReadBytes),
            EndWriteGb = ToGb(last.WriteBytes),
            EndReadGb = ToGb(last.ReadBytes),
            DayWriteGb = DiffGb(last.WriteBytes, first.WriteBytes),
            DayReadGb = DiffGb(last.ReadBytes, first.ReadBytes),
            MaxTempC = maxTemp,
            MinTempC = minTemp,
        };

        string monthFile = MonthFile(settings.DataPath, date, disk.Model, disk.Serial);
        try
        {
            XlsxStore.AppendDayRow(monthFile, row);
        }
        catch (Exception ex)
        {
            return $"导出 {date:yyyy-MM-dd} 失败: {ex.Message}";
        }

        try
        {
            File.WriteAllText(MarkerFile(settings.DataPath, date, disk.Serial),
                $"exported at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
        catch { }

        return $"已汇总 {date:yyyy-MM-dd} {disk.Model} → {Path.GetFileName(monthFile)}";
    }

    /// <summary>启动补写：把 records 里所有“今天之前”且未导出的天补齐</summary>
    public static void Backfill(AppSettings settings, List<DiskInfo> selectedDisks)
    {
        var today = DateTime.Today;
        string rec = RecordsDir(settings.DataPath);
        if (!Directory.Exists(rec)) return;

        int count = 0;
        List<string> errors = new();
        foreach (string dir in Directory.GetDirectories(rec))
        {
            string name = Path.GetFileName(dir);
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime date)) continue;
            if (date >= today) continue; // 当天数据不完整，不导出

            foreach (var disk in selectedDisks)
            {
                string msg = ExportDay(settings, disk, date);
                if (msg == null) continue;
                if (msg.Contains("失败")) errors.Add(msg);
                else { AppLog.Post(msg); count++; }
            }
        }
        if (count > 0) AppLog.Post($"启动补写完成，共汇总 {count} 条记录");
        foreach (var e in errors) AppLog.Post(e);
    }

    /// <summary>读取某天的记录文件(按时间排序)。供图表等使用</summary>
    public static List<RecordEntry> LoadRecords(string file)
    {
        var list = new List<RecordEntry>();
        try
        {
            foreach (string line in File.ReadAllLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var e = JsonSerializer.Deserialize<RecordEntry>(line);
                    if (e != null) list.Add(e);
                }
                catch { }
            }
        }
        catch { }
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    private static double? ToGb(double? bytes) => bytes == null ? null : bytes.Value / GbDivisor;

    internal static double? DiffGb(double? end, double? start)
    {
        if (end == null || start == null) return null;
        double diff = end.Value - start.Value;
        if (diff < 0) return null; // SMART 计数回绕/重置，视为无效
        return diff / GbDivisor;
    }
}
