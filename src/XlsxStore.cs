using ClosedXML.Excel;
using System.IO;

namespace SsdMonitor;

/// <summary>xlsx 表格读写：每月每盘一个文件，按天追加一行</summary>
public static class XlsxStore
{
    public static readonly string[] Headers =
    {
        "日期", "型号", "序列号",
        "当天开始总写入量(GB)", "当天开始总读取量(GB)",
        "当天结束总写入量(GB)", "当天结束总读取量(GB)",
        "当天总写入量(GB)", "当天总读取量(GB)",
        "最高温度(°C)", "最低温度(°C)",
    };

    public static void AppendDayRow(string filePath, DayRow row)
    {
        using var wb = File.Exists(filePath) ? new XLWorkbook(filePath) : new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Count > 0 ? wb.Worksheet(1) : wb.AddWorksheet("数据");

        bool isNew = ws.Cell(1, 1).IsEmpty();
        int r;
        if (isNew)
        {
            r = 1;
            for (int i = 0; i < Headers.Length; i++)
                ws.Cell(r, i + 1).Value = Headers[i];
            var header = ws.Range(1, 1, 1, Headers.Length);
            header.Style.Font.Bold = true;
            header.Style.Fill.BackgroundColor = XLColor.FromHtml("#D9E2F3");
            header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            header.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Column(1).Width = 13;
            ws.Column(2).Width = 34;
            ws.Column(3).Width = 36;
            for (int i = 4; i <= 9; i++) ws.Column(i).Width = 19;
            ws.Column(10).Width = 13;
            ws.Column(11).Width = 13;
            ws.SheetView.FreezeRows(1);
            r = 2;
        }
        else
        {
            r = (ws.LastRowUsed()?.RowNumber() ?? 1) + 1;
        }

        var dateCell = ws.Cell(r, 1);
        dateCell.Value = row.Date;
        dateCell.Style.DateFormat.Format = "yyyy-mm-dd";
        ws.Cell(r, 2).Value = row.Model;
        ws.Cell(r, 3).Value = row.Serial;

        SetGb(ws.Cell(r, 4), row.StartWriteGb);
        SetGb(ws.Cell(r, 5), row.StartReadGb);
        SetGb(ws.Cell(r, 6), row.EndWriteGb);
        SetGb(ws.Cell(r, 7), row.EndReadGb);
        SetGb(ws.Cell(r, 8), row.DayWriteGb);
        SetGb(ws.Cell(r, 9), row.DayReadGb);
        SetTemp(ws.Cell(r, 10), row.MaxTempC);
        SetTemp(ws.Cell(r, 11), row.MinTempC);

        wb.SaveAs(filePath);
    }

    private static void SetGb(IXLCell cell, double? value)
    {
        if (value == null) return;
        cell.Value = Math.Round(value.Value, 2);
        cell.Style.NumberFormat.Format = "0.00";
    }

    private static void SetTemp(IXLCell cell, int? value)
    {
        if (value == null) return;
        cell.Value = value.Value;
        cell.Style.NumberFormat.Format = "0";
    }
}
