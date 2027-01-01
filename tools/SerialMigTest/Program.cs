using System;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using SsdMonitor;

class Program
{
    static int failures = 0;

    static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (!ok) failures++;
    }

    static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string root = Path.Combine(Path.GetTempPath(), "SerialMigTest_" + Guid.NewGuid().ToString("N"));
        string data = Path.Combine(root, "SmartData");
        Directory.CreateDirectory(data);

        const string oldSn = "0123_4567_89AB_CDEF_0000_1111_2222_3333";
        const string newSn = "TESTSN000001";
        const string model = "Example NVMe SSD";
        var date = new DateTime(2026, 12, 14);

        var settings = new AppSettings
        {
            DataPath = data,
            SelectedSerials = new() { oldSn, "OTHER" },
            TaskbarSerials = new() { oldSn },
        };

        // 造旧数据: 记录文件 + 导出标记 + 用旧序列号的 xlsx
        string recFile = DailyExporter.RecordFile(data, date, oldSn);
        Directory.CreateDirectory(Path.GetDirectoryName(recFile));
        File.WriteAllText(recFile, "{\"Time\":\"2026-12-14T08:00:00\",\"WriteBytes\":1000000000,\"ReadBytes\":2000000000,\"TempC\":35}\n");
        string oldMarker = DailyExporter.MarkerFile(data, date, oldSn);
        File.WriteAllText(oldMarker, "exported");

        string oldXlsx = DailyExporter.MonthFile(data, date, model, oldSn);
        XlsxStore.AppendDayRow(oldXlsx, new DayRow
        {
            Date = date, Model = model, Serial = oldSn,
            StartWriteGb = 1, StartReadGb = 2, EndWriteGb = 3, EndReadGb = 4,
            DayWriteGb = 2, DayReadGb = 2, MaxTempC = 40, MinTempC = 30,
        });
        Check("旧 xlsx 文件已创建", File.Exists(oldXlsx));

        var disks = new System.Collections.Generic.List<DiskInfo>
        {
            new DiskInfo { Model = model, Serial = newSn, LegacySerial = oldSn },
        };

        SerialMigrator.Migrate(settings, disks);
        SerialMigrator.Migrate(settings, disks); // 幂等：再跑一次不应出错

        Check("config.SelectedSerials 已替换", settings.SelectedSerials.Contains(newSn) && !settings.SelectedSerials.Contains(oldSn) && settings.SelectedSerials.Contains("OTHER"));
        Check("config.TaskbarSerials 已替换", settings.TaskbarSerials.Count == 1 && settings.TaskbarSerials[0] == newSn);
        Check("旧记录文件已不存在", !File.Exists(recFile));
        string newRec = DailyExporter.RecordFile(data, date, newSn);
        Check("新记录文件存在", File.Exists(newRec));
        Check("旧导出标记已不存在", !File.Exists(oldMarker));
        Check("新导出标记存在", File.Exists(DailyExporter.MarkerFile(data, date, newSn)));

        string newXlsx = DailyExporter.MonthFile(data, date, model, newSn);
        Check("旧 xlsx 文件已不存在", !File.Exists(oldXlsx));
        Check("新 xlsx 文件存在", File.Exists(newXlsx));
        if (File.Exists(newXlsx))
        {
            using var wb = new XLWorkbook(newXlsx);
            var ws = wb.Worksheet(1);
            Check("xlsx 表内序列号列已更新", ws.Cell(2, 3).GetString() == newSn);
            Check("xlsx 其它列保留", ws.Cell(2, 2).GetString() == model && ws.Cell(2, 1).GetString().StartsWith("2026"));
        }

        // 不存在旧文件时迁移不应报错/改动
        settings.SelectedSerials = new() { "X" };
        settings.TaskbarSerials = new();
        SerialMigrator.Migrate(settings, disks);
        Check("无旧数据时 config 不被误改", settings.SelectedSerials.Count == 1 && settings.SelectedSerials[0] == "X");

        try { Directory.Delete(root, true); } catch { }
        Console.WriteLine(failures == 0 ? "ALL PASS" : $"FAILURES: {failures}");
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }
}
