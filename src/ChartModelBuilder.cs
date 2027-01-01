using System.Globalization;
using System.IO;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace SsdMonitor;

/// <summary>历史图表数据加载与 OxyPlot 模型构建(线状图 + 饼图)</summary>
public static class ChartModelBuilder
{
    public const string RangeToday = "今天";
    public const string Range7Days = "最近7天";
    public const string Range30Days = "最近30天";
    public const string RangeAll = "全部";

    // 配色
    private static readonly OxyColor ColorTemp = OxyColor.Parse("#FFB26B");
    private static readonly OxyColor ColorCpu = OxyColor.Parse("#FF8296");
    private static readonly OxyColor ColorGpu = OxyColor.Parse("#ADA1FF");
    private static readonly OxyColor ColorWrite = OxyColor.Parse("#69B3FF");
    private static readonly OxyColor ColorRead = OxyColor.Parse("#54DEC5");
    private static readonly OxyColor ColorDaily = OxyColor.Parse("#F7D577");

    private static readonly OxyColor[] PiePalette =
    {
        ColorRead, ColorWrite, ColorGpu, ColorCpu, ColorTemp, ColorDaily,
        OxyColor.Parse("#52BED7"), OxyColor.Parse("#7283E3"), OxyColor.Parse("#D3A2C4"),
        OxyColor.FromRgb(0x90, 0xA4, 0xAE), OxyColor.FromRgb(0xF0, 0x62, 0x92), OxyColor.FromRgb(0xCE, 0xD9, 0x77),
    };

    /// <summary>加载指定时间范围内的全部记录</summary>
    public static List<RecordEntry> LoadRangeRecords(string dataPath, string serial, string rangeKey)
    {
        var list = new List<RecordEntry>();
        string recDir = DailyExporter.RecordsDir(dataPath);
        if (!Directory.Exists(recDir)) return list;

        DateTime today = DateTime.Today;
        DateTime from = rangeKey switch
        {
            RangeToday => today,
            Range7Days => today.AddDays(-6),
            Range30Days => today.AddDays(-29),
            _ => DateTime.MinValue.Date,
        };

        foreach (string dir in Directory.GetDirectories(recDir))
        {
            string name = Path.GetFileName(dir);
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime day)) continue;
            if (day > today) continue;
            if (day < from) continue;
            string file = DailyExporter.RecordFile(dataPath, day, serial);
            if (File.Exists(file))
                list.AddRange(DailyExporter.LoadRecords(file));
        }
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    public sealed record HistoryCharts(ChartTimeline Timeline, PlotModel Temp, PlotModel CpuTemp, PlotModel GpuTemp, PlotModel Write,
        PlotModel Read, PlotModel DailyWrite, DailyPie WritePie, DailyPie ReadPie,
        IReadOnlyDictionary<DateTime, double?> DailyWriteGb)
    {
        public PlotModel[] Trends { get; } = [Temp, CpuTemp, GpuTemp, Write, Read, DailyWrite];
    }

    public sealed record DailyPie(PlotModel Model, string Metric, double? TodayGb, double TotalGb,
        IReadOnlyList<PieItem> Items)
    {
        public string TodayText => TodayGb is double gb ? FormatGb(gb) : "—";
        public string TodayLabel => $"今日{Metric}";
        public string TotalText => FormatGb(TotalGb);
        public string Heading => $"每日{Metric}分布";
    }

    public sealed record PieItem(string Label, string Fill, string Amount, string Share);

    internal static string FormatGb(double gb) => gb is > 0 and < 0.01
        ? $"{gb * 1000:0.###} MB" : $"{gb:N2} GB";

    /// <summary>同一批按时间排序的记录同时生成各项趋势图与两个按日占比图。</summary>
    public static HistoryCharts BuildCharts(List<RecordEntry> records, double intervalSeconds)
    {
        var timeline = new ChartTimeline(records, intervalSeconds);
        var temp = NewLine("硬盘温度", ColorTemp, temperature: true);
        var cpu = NewLine("CPU 温度", ColorCpu, temperature: true);
        var gpu = NewLine("GPU 温度", ColorGpu, temperature: true);
        var write = NewLine("累计写入", ColorWrite);
        var read = NewLine("累计读取", ColorRead);
        var dailyWrite = NewLine("每日写入", ColorDaily, daily: true);

        var days = new List<DayTotals>();
        RecordEntry previous = null;
        foreach (var entry in records)
        {
            bool gap = previous != null && timeline.HasGap(previous, entry);
            double x = DateTimeAxis.ToDouble(entry.Time);
            if (entry.TempC is int t)
                AddPoint(temp, x, t, gap || previous?.TempC == null);
            if (entry.CpuTempC is double cpuC)
                AddPoint(cpu, x, cpuC, gap || previous?.CpuTempC == null);
            if (entry.GpuTempC is double gpuC)
                AddPoint(gpu, x, gpuC, gap || previous?.GpuTempC == null);
            if (entry.WriteBytes is double w)
                AddPoint(write, x, w / DailyExporter.GbDivisor, gap || previous?.WriteBytes == null);
            if (entry.ReadBytes is double r)
                AddPoint(read, x, r / DailyExporter.GbDivisor, gap || previous?.ReadBytes == null);

            if (days.Count == 0 || days[^1].Day != entry.Time.Date)
                days.Add(new DayTotals(entry.Time.Date));
            days[^1].Add(entry);
            previous = entry;
        }

        foreach (var day in days)
        {
            if (day.WriteGb is not double gb) continue;
            // 每个自然日一条独立横线，午夜的两个端点不连接。今日表示已记录的增量。
            AddPoint(dailyWrite, DateTimeAxis.ToDouble(day.Day), gb, true);
            AddPoint(dailyWrite, DateTimeAxis.ToDouble(day.Day.AddDays(1)), gb, false);
        }

        return new HistoryCharts(timeline, LineModel(temp, timeline), LineModel(cpu, timeline), LineModel(gpu, timeline),
            LineModel(write, timeline), LineModel(read, timeline), LineModel(dailyWrite, timeline),
            BuildPie(days, "写入", day => day.WriteGb), BuildPie(days, "读取", day => day.ReadGb),
            days.ToDictionary(day => day.Day, day => day.WriteGb));
    }

    private static void AddPoint(LineSeries line, double x, double y, bool gap)
    {
        if (gap && line.Points.Count > 0) line.Points.Add(DataPoint.Undefined);
        line.Points.Add(new DataPoint(x, y));
    }

    private static LineSeries NewLine(string title, OxyColor color, bool daily = false, bool temperature = false) => new()
    {
        Title = title,
        Color = color,
        StrokeThickness = daily ? 2.6 : 1.7,
        BrokenLineStyle = LineStyle.None,
        MarkerType = MarkerType.Circle, // 中断前后只有一次采样的孤点也要可见
        MarkerSize = daily ? 2 : 1.5,
        MarkerResolution = daily ? 0 : 9,
        MarkerFill = color,
        MarkerStroke = OxyColor.Parse("#141D2C"),
        MarkerStrokeThickness = daily ? 1 : 0,
        CanTrackerInterpolatePoints = false,
        TrackerFormatString = "{0}  {4:0.####}" + (temperature ? " °C" : " GB") + "\n{2:yyyy-MM-dd HH:mm:ss}",
    };

    private static PlotModel LineModel(LineSeries line, ChartTimeline timeline)
    {
        var model = NewBaseModel();
        // 左右留白固定，避免不同数量级的纵轴标签挤偏时间刻度。
        model.PlotMargins = new OxyThickness(38, 9, 78, 25);
        model.Axes.Add(timeline.CreateAxis());
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Right,
            IsAxisVisible = line.Points.Count != 0,
            IsPanEnabled = false, IsZoomEnabled = false,
            MinimumPadding = 0.12, MaximumPadding = 0.12,
            IntervalLength = 32,
            TickStyle = TickStyle.None,
            AxisTickToLabelDistance = 9,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(22, 159, 185, 211),
        });
        if (line.Points.Count > 0) model.Series.Add(line);
        return model;
    }

    private sealed class DayTotals(DateTime day)
    {
        public DateTime Day { get; } = day;
        private double? _firstWrite, _lastWrite, _firstRead, _lastRead;
        public double? WriteGb => DailyExporter.DiffGb(_lastWrite, _firstWrite);
        public double? ReadGb => DailyExporter.DiffGb(_lastRead, _firstRead);

        public void Add(RecordEntry entry)
        {
            if (entry.WriteBytes.HasValue)
            {
                _firstWrite ??= entry.WriteBytes;
                _lastWrite = entry.WriteBytes;
            }
            if (entry.ReadBytes.HasValue)
            {
                _firstRead ??= entry.ReadBytes;
                _lastRead = entry.ReadBytes;
            }
        }
    }

    private static DailyPie BuildPie(List<DayTotals> days, string metric, Func<DayTotals, double?> value)
    {
        var model = NewBaseModel();
        var today = DateTime.Today;
        var current = days.LastOrDefault(day => day.Day == today);
        double? todayGb = current == null ? null : value(current);
        var items = new List<PieItem>();
        var daily = days.Select((d, i) => (d.Day, Gb: value(d) ?? 0, Color: PiePalette[(days.Count - i - 1) % PiePalette.Length]))
            .Where(d => d.Gb > 0).ToList();
        double total = daily.Sum(d => d.Gb);
        if (total == 0)
            return new DailyPie(model, metric, todayGb, total, items);

        var pie = new PieSeries
        {
            StartAngle = -90, InnerDiameter = 0.72, Diameter = 0.98,
            StrokeThickness = 1.8, Stroke = OxyColor.Parse("#141D2C"),
            InsideLabelFormat = null, OutsideLabelFormat = null,
            TrackerFormatString = "{1}  {2:0.####} GB  ({3:P1})",
        };

        void AddSlice(string label, double gb, OxyColor color)
        {
            pie.Slices.Add(new PieSlice(label, gb) { Fill = color });
            double percent = gb / total * 100;
            items.Add(new PieItem(label, color.ToString(), FormatGb(gb),
                percent < 0.1 ? "<0.1%" : $"{percent:0.#}%"));
        }

        // 超过 30 天时保留今天和占比最大的日期，其余合并。两个饼图中同一天使用同一颜色。
        const int maxSlices = 30;
        int keep = daily.Count > maxSlices ? maxSlices - 1 : daily.Count;
        var ranked = daily.OrderByDescending(d => d.Day == today).ThenByDescending(d => d.Gb).ToList();
        bool showYear = daily[0].Day.Year != daily[^1].Day.Year;
        foreach (var d in ranked.Take(keep).OrderByDescending(d => d.Day))
            AddSlice(d.Day == today ? "今天" : d.Day.ToString(showYear ? "yy-MM-dd" : "MM-dd"), d.Gb, d.Color);
        if (daily.Count > keep)
            AddSlice($"其他({daily.Count - keep}天)", ranked.Skip(keep).Sum(d => d.Gb), OxyColor.FromRgb(0x8A, 0x8F, 0xA8));

        model.Series.Add(pie);
        return new DailyPie(model, metric, todayGb, total, items);
    }

    private static PlotModel NewBaseModel() => new()
    {
        Background = OxyColors.Transparent,
        Padding = new OxyThickness(0),
        DefaultFont = "Microsoft YaHei UI",
        DefaultFontSize = 11,
        TextColor = OxyColor.Parse("#98AAC2"),
        TitleColor = OxyColor.FromRgb(0xB6, 0xBF, 0xD4),
        TitleFontSize = 12,
        PlotAreaBorderThickness = new OxyThickness(0),
        IsLegendVisible = false,
    };
}

