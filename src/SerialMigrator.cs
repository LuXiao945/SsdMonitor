using System.IO;
using ClosedXML.Excel;

namespace SsdMonitor;

/// <summary>
/// 一次性数据迁移：旧版以 Windows WMI 序列号(NVMe 为 NGUID/EUI-64)作为硬盘标识，
/// 新版改用 NVMe Identify Controller 的真实序列号(SN)。
/// 迁移：config 里的勾选、records 记录文件、已导出标记、每月 xlsx 文件名及表内“序列号”列。
/// 幂等：找不到旧文件时什么也不做；目标文件已存在时不覆盖。
/// </summary>
public static class SerialMigrator
{
    public static void Migrate(AppSettings settings, List<DiskInfo> disks)
    {
        if (settings == null || disks == null) return;
        bool cfgChanged = false;

        foreach (var disk in disks)
        {
            string oldS = disk.LegacySerial;
            string newS = disk.Serial;
            if (string.IsNullOrEmpty(oldS) || string.IsNullOrEmpty(newS) || oldS == newS) continue;

            cfgChanged |= ReplaceSerial(settings.SelectedSerials, oldS, newS);
            cfgChanged |= ReplaceSerial(settings.TaskbarSerials, oldS, newS);

            string oldSan = DailyExporter.Sanitize(oldS);
            string newSan = DailyExporter.Sanitize(newS);
            if (oldSan == newSan) continue;

            MigrateRecords(settings, oldSan, newSan);
            MigrateXlsx(settings, oldS, newS, oldSan, newSan);
        }

        if (cfgChanged)
        {
            try { SettingsService.Save(settings); } catch { }
        }
    }

    private static bool ReplaceSerial(List<string> list, string oldS, string newS)
    {
        if (list == null) return false;
        bool changed = false;
        var keep = new List<string>();
        var seen = new HashSet<string>();
        foreach (string s in list)
        {
            string v = s;
            if (s == oldS) { v = newS; changed = true; }
            if (seen.Add(v)) keep.Add(v);
            else changed = true; // 去掉重复项
        }
        if (changed)
        {
            list.Clear();
            list.AddRange(keep);
        }
        return changed;
    }

    private static void MigrateRecords(AppSettings settings, string oldSan, string newSan)
    {
        try
        {
            string rec = DailyExporter.RecordsDir(settings.DataPath);
            if (!Directory.Exists(rec)) return;
            foreach (string dayDir in Directory.GetDirectories(rec))
            {
                RenameIfExists(Path.Combine(dayDir, oldSan + ".jsonl"),
                               Path.Combine(dayDir, newSan + ".jsonl"));
                RenameIfExists(Path.Combine(dayDir, "_exported_" + oldSan + ".marker"),
                               Path.Combine(dayDir, "_exported_" + newSan + ".marker"));
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("迁移记录文件失败: " + ex.Message);
        }
    }

    private static void MigrateXlsx(AppSettings settings, string oldS, string newS, string oldSan, string newSan)
    {
        try
        {
            if (!Directory.Exists(settings.DataPath)) return;
            foreach (string file in Directory.GetFiles(settings.DataPath, "*.xlsx"))
            {
                string baseName = Path.GetFileNameWithoutExtension(file);
                if (!baseName.EndsWith("_" + oldSan, StringComparison.OrdinalIgnoreCase)) continue;

                string newBase = baseName.Substring(0, baseName.Length - oldSan.Length) + newSan;
                string newPath = Path.Combine(Path.GetDirectoryName(file) ?? settings.DataPath, newBase + ".xlsx");
                if (File.Exists(newPath))
                {
                    AppLog.Post("迁移表格跳过(目标已存在): " + Path.GetFileName(file));
                    continue;
                }
                try
                {
                    using (var wb = new XLWorkbook(file))
                    {
                        bool modified = false;
                        foreach (var ws in wb.Worksheets)
                        {
                            int col = FindSerialColumn(ws);
                            if (col <= 0) continue;
                            int lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;
                            for (int r = 2; r <= lastRow; r++)
                            {
                                var cell = ws.Cell(r, col);
                                if (cell.GetString() == oldS)
                                {
                                    cell.Value = newS;
                                    modified = true;
                                }
                            }
                        }
                        if (modified) wb.Save();
                    }
                    File.Move(file, newPath);
                }
                catch (IOException ex)
                {
                    AppLog.Post("迁移表格跳过(可能被 Excel 占用): " + Path.GetFileName(file) + " — " + ex.Message);
                }
                catch (Exception ex)
                {
                    AppLog.Post("迁移表格失败: " + Path.GetFileName(file) + " — " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("扫描表格失败: " + ex.Message);
        }
    }

    private static void RenameIfExists(string oldPath, string newPath)
    {
        try
        {
            if (!File.Exists(oldPath) || File.Exists(newPath)) return;
            File.Move(oldPath, newPath);
        }
        catch (Exception ex)
        {
            AppLog.Post("重命名文件失败: " + Path.GetFileName(oldPath) + " — " + ex.Message);
        }
    }

    private static int FindSerialColumn(IXLWorksheet ws)
    {
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        for (int c = 1; c <= lastCol; c++)
        {
            if (ws.Cell(1, c).GetString().Trim() == "序列号") return c;
        }
        return -1;
    }
}
