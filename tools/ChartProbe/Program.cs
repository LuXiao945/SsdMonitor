using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using SsdMonitor;

class Program
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static List<DataPoint> Points(PlotModel model) => model.Series.OfType<LineSeries>().Single().Points;

    static void Export(PlotModel model, string name, int width = 1000, int height = 180)
    {
        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name + ".png"));
        new OxyPlot.Wpf.PngExporter { Width = width, Height = height }.Export(model, file);
        if (model.GetLastPlotException() is Exception ex) throw new InvalidOperationException(name, ex);
        Check(file.Length > 0, $"{name} 未能导出");
    }

    [STAThread]
    static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        TemperatureDevice.VerifyPackage();
        if (args.FirstOrDefault() == TemperatureHost.Mode)
        {
            AppLog.Posted += Console.WriteLine;
            Environment.ExitCode = TemperatureHost.Run(args);
            return;
        }
        if (args.SequenceEqual(["--test-temperature-device"]))
        {
            if ((TemperatureDevice.AlreadyInstalled() && !TemperatureDevice.PendingRemoval()) || !TemperatureDevice.IsAdmin())
                throw new InvalidOperationException("测温测试要求管理员权限且不能存在其他 PawnIO 服务");
            AppLog.Posted += Console.WriteLine;
            var session = CpuTemperatureReader.Host;
            session.Start();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    double? value = CpuTemperatureReader.Read();
                    Console.WriteLine($"{CpuTemperatureReader.Status} {value:0.#} °C");
                    if (!value.HasValue) Environment.ExitCode = 3;
                    Thread.Sleep(800);
                }
            }
            finally
            {
                session.Dispose();
                if (TemperatureDevice.PendingRemoval()) Console.WriteLine("驱动服务仍在等待 Windows 清理");
                else if (TemperatureDevice.AlreadyInstalled()) Environment.ExitCode = 4;
            }
            return;
        }
        string dataPath = Path.Combine(AppContext.BaseDirectory, "fakedata");
        string serial = "FAKE_SERIAL_123";
        var rnd = new Random(42);
        ProcessUsageChecks.Run(dataPath, args.Contains("--live"));

        // 模拟每 30 分钟采样，中途关机 4 小时。早晚负载不同，保留固定的日总量用于校验。
        var json = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        double writeBase = 14_500_000_000_000;
        double readBase = 49_000_000_000_000;
        int[] writeGb = [160, 80, 120, 40, 140, 60, 100];
        int[] readGb = [12, 84, 36, 72, 48, 24, 60];
        for (int d = 29; d >= 0; d--)
        {
            DateTime day = DateTime.Today.AddDays(-d);
            string dir = Path.Combine(dataPath, "records", day.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, serial + ".jsonl");
            using var sw = new StreamWriter(file, false, new System.Text.UTF8Encoding(false));
            double dayWrite = writeGb[d % 7] * 1e9;
            double dayRead = readGb[d % 7] * 1e9;
            double morning = 9 + rnd.NextDouble() * 3;
            double evening = 18 + rnd.NextDouble() * 3;
            double intensity = 0.6 + rnd.NextDouble() * 0.4;
            for (int i = 0; i < 48; i++)
            {
                if (d == 4 && i >= 20 && i < 28) continue;
                DateTime t = day.AddMinutes(i * 30);
                double frac = (double)i / 47.0;
                double hour = i / 2.0;
                double work = Math.Exp(-Math.Pow((hour - morning) / 2.4, 2));
                double graphics = intensity * Math.Exp(-Math.Pow((hour - evening) / 2.0, 2));
                double w = writeBase + dayWrite * (frac - 0.13 * Math.Sin(frac * Math.Tau));
                double r = readBase + dayRead * (frac - 0.05 * Math.Sin(frac * Math.Tau * 2));
                double temp = 33 + work * 7 + graphics * 10 + rnd.NextDouble() * 1.8;
                var entry = new RecordEntry
                {
                    Time = t,
                    WriteBytes = w,
                    ReadBytes = r,
                    TempC = (int)Math.Round(temp),
                    CpuTempC = Math.Round(38 + work * 19 + graphics * 14 + rnd.NextDouble() * 4, 1),
                    GpuTempC = Math.Round(36 + work * 6 + graphics * 30 + rnd.NextDouble() * 2, 1),
                    Leaders = d == 0 && i == 47 ? new("Renderer.exe", "VideoPlayer.exe", "Backup.exe")
                        : d == 2 && i == 47 ? new("Compiler.exe", "ModelViewer.exe", "Archive.exe") : null,
                };
                sw.WriteLine(JsonSerializer.Serialize(entry, json));
                if (i == 47) { writeBase = w; readBase = r; }
            }
        }

        var records = ChartModelBuilder.LoadRangeRecords(dataPath, serial, ChartModelBuilder.Range7Days);
        Check(records.Count == 7 * 48 - 8, "最近 7 天记录数错误");
        var charts = ChartModelBuilder.BuildCharts(records, 1800);
        Export(charts.Temp, "temperature");
        Export(charts.CpuTemp, "cpu_temperature");
        Export(charts.GpuTemp, "gpu_temperature");
        Export(charts.Write, "write");
        Export(charts.Read, "read");
        Export(charts.DailyWrite, "daily_write");
        Export(charts.WritePie.Model, "pie_write", 400, 320);
        Export(charts.ReadPie.Model, "pie_read", 400, 320);

        var models = charts.Trends;
        var axes = models.Select(m => m.Axes.OfType<DateTimeAxis>().Single()).ToArray();
        Check(axes.All(a => a.ActualMinimum == axes[0].ActualMinimum && a.ActualMaximum == axes[0].ActualMaximum
            && a.ActualMajorStep == axes[0].ActualMajorStep && a.Transform(a.ActualMinimum) == axes[0].Transform(a.ActualMinimum)
            && a.Transform(a.ActualMaximum) == axes[0].Transform(a.ActualMaximum)), "图表时间轴或绘图区未对齐");
        double min = axes[0].ActualMinimum, max = axes[0].ActualMaximum;
        Check(min == DateTimeAxis.ToDouble(records[0].Time.Date)
            && max == DateTimeAxis.ToDouble(records[^1].Time.Date.AddDays(1)), "时间轴未覆盖完整的首末日期");
        double gap = DateTimeAxis.ToDouble(DateTime.Today.AddDays(-4).AddHours(12));
        Check(axes.All(a => charts.Timeline.FindSample(a, a.Transform(gap)) == null), "关机空档不应提示其他时刻的值");
        double point = DateTimeAxis.ToDouble(records[7].Time);
        Check(axes.All(a => charts.Timeline.FindSample(a, a.Transform(point)) == records[7]), "六图对照点不一致");
        axes[0].Zoom(point + 0.002, point + 0.01);
        Check(charts.Timeline.FindSample(axes[0], axes[0].Transform(point + 0.005)) == null, "不应提示视区之外的记录");
        axes[2].Zoom(min + 1, max - 1);
        Check(axes.All(a => a.ActualMinimum == min + 1 && a.ActualMaximum == max - 1), "缩放未同步");
        axes[1].Pan(10);
        Check(axes.All(a => a.ActualMinimum == axes[1].ActualMinimum && a.ActualMaximum == axes[1].ActualMaximum)
            && axes[1].ActualMinimum != min + 1, "平移未同步");
        var refreshed = ChartModelBuilder.BuildCharts(records, 1800);
        refreshed.Timeline.SetView(charts.Timeline.View);
        Export(refreshed.Read, "refreshed");
        Check(refreshed.Read.Axes[0].ActualMinimum == axes[1].ActualMinimum &&
            refreshed.Read.Axes[0].ActualMaximum == axes[1].ActualMaximum, "刷新后缩放丢失");
        axes[3].Reset();
        Check(axes.All(a => a.ActualMinimum == min && a.ActualMaximum == max), "复位未同步");
        foreach (var model in models.Where(m => m != charts.DailyWrite))
        {
            var points = Points(model);
            Check(points.Count(p => !p.IsDefined()) == 1, "关机空档应断开，跨午夜连续采样应相连");
            Check(points.Where(p => p.IsDefined()).Select(p => p.X).SequenceEqual(records.Select(r => DateTimeAxis.ToDouble(r.Time))),
                "采样点丢失或时间错误");
        }
        Check(Points(charts.CpuTemp).Where(p => p.IsDefined()).Select(p => p.Y).SequenceEqual(records.Select(r => r.CpuTempC.Value))
            && Points(charts.GpuTemp).Where(p => p.IsDefined()).Select(p => p.Y).SequenceEqual(records.Select(r => r.GpuTempC.Value)),
            "CPU 或 GPU 温度与记录不符");
        CheckDailySegments(charts.DailyWrite, records);
        Check(charts.WritePie.TodayGb == 160 && charts.ReadPie.TodayGb == 12, "今日读写量计算错误");
        var writes = charts.WritePie.Model.Series.OfType<PieSeries>().Single().Slices;
        var reads = charts.ReadPie.Model.Series.OfType<PieSeries>().Single().Slices;
        Check(writes.Count == 7 && writes.Sum(s => s.Value) == 700, "每日写入量错误");
        Check(reads.Count == 7 && reads.Sum(s => s.Value) == 336, "每日读取量错误");
        CheckGaps();
        CheckPies();

        // 回归测试: 在 WPF 上下文中实例化 ChartWindow(复现之前 InitializeComponent 期间事件触发导致的 NRE)
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        App.Settings = new AppSettings { DataPath = dataPath };
        PreviewWindows();
        var disk = new DiskInfo { Serial = serial, Model = "NVMe SSD 2 TB" };
        var win = new ChartWindow(disk);
        RenderWindow(win, "window", 1304, 802);
        var initial = (ChartModelBuilder.HistoryCharts)win.DataContext;
        var visible = initial.Trends;
        Check(visible.All(m => m.PlotArea.Width > 0 && m.PlotArea.Left == initial.Temp.PlotArea.Left
            && m.PlotArea.Width == initial.Temp.PlotArea.Width), "窗口中六张图表的绘图区未对齐");
        CheckPointSelection(win, visible, gap);
        initial.Temp.Axes[0].ZoomAt(2, gap);
        RenderWindow(win, "zoom", 1304, 802);
        Check(visible.All(m => m.Axes[0].ActualMinimum == initial.Temp.Axes[0].ActualMinimum
            && m.Axes[0].ActualMaximum == initial.Temp.Axes[0].ActualMaximum), "窗口内局部缩放未同步");
        ((ListBox)win.FindName("Ranges")).SelectedIndex = 2;
        RenderWindow(win, "month", 940, 605);
        var month = (ChartModelBuilder.HistoryCharts)win.DataContext;
        Check(month.ReadPie.Items.Count == 30 && month.WritePie.Items.Count == 30, "最近30天的明细不完整");
        Check(month.Timeline.View == null, "切换时段后应重置缩放");
        ((CheckBox)win.FindName("ChkTemp")).IsChecked = false;
        ((ListBox)win.FindName("Ranges")).SelectedIndex = 0;
        RenderWindow(win, "compact", 940, 605);
        var data = (ChartModelBuilder.HistoryCharts)win.DataContext;
        Check(data.ReadPie.TotalGb == 12 && data.WritePie.TotalGb == 160, "切换今天失败");
        CheckDailySegments(data.DailyWrite, records.Where(r => r.Time.Date == DateTime.Today).ToList());
        win.Close();
        var empty = new ChartWindow(new DiskInfo { Serial = "NO_RECORDS" });
        RenderWindow(empty, "empty", 940, 605);
        empty.Close();
        Console.WriteLine("温度记录、每日水平线、进程排名、选点、断线、六图时间轴、读写饼图和窗口渲染均通过。");
    }

    static void PreviewWindows()
    {
        List<DiskInfo> disks = [
            new() { Serial = "TEST12345678", Model = "NVMe SSD 2 TB", MediaType = 4, BusType = 17 },
            new() { Serial = "TEST56789012", Model = "SATA SSD 1 TB", MediaType = 4, BusType = 11 }
        ];
        var main = new MainWindow(preview: true);
        ((ItemsControl)main.FindName("DisksPanel")).ItemsSource = disks.Select((disk, i) => new DiskCardVm
        {
            Model = disk.Model, TypeBadge = disk.TypeText, SerialText = "SN  " + disk.Serial,
            StatusBadge = "正常", StatusBrush = Brushes.MediumAquamarine,
            CurrTemp = i == 0 ? "38 °C" : "33 °C", TodayMin = "29 °C", TodayMax = i == 0 ? "43 °C" : "37 °C",
            TotalWrite = i == 0 ? "17,540.00" : "4,388.31", TotalRead = i == 0 ? "50,440.00" : "7,591.80",
            TodayWrite = i == 0 ? "160.00" : "3.16", TodayRead = i == 0 ? "12.00" : "65.28",
        }).ToList();
        ((TextBlock)main.FindName("TxtGpuTemp")).Text = "46 °C";
        ((TextBlock)main.FindName("TxtStatus")).Text = "2 块硬盘   ·   间隔 30 分钟   ·   上次记录 15:00:00";
        ((TextBlock)main.FindName("TxtCountdown")).Text = "下次记录  12:39";
        ((TextBox)main.FindName("LogBox")).Text = "[14:30:00] 开始记录，间隔 30 分钟，共 2 块硬盘\n[15:00:00] 已记录 2 块硬盘";
        RenderWindow(main, "main", 984, 659);
        RenderWindow(main, "main-small", 664, 461);
        main.Close();
        var settings = new SettingsWindow(new AppSettings
        {
            SelectedSerials = disks.Select(d => d.Serial).ToList(), TaskbarSerials = [disks[0].Serial],
            DataPath = @"E:\SmartData"
        }, disks);
        RenderWindow(settings, "settings", 644, 701);
        RenderWindow(settings, "settings-small", 534, 471);
        settings.Close();
    }

    static void CheckDailySegments(PlotModel model, List<RecordEntry> records)
    {
        var points = Points(model);
        int i = 0;
        foreach (var group in records.Where(r => r.WriteBytes != null).GroupBy(r => r.Time.Date))
        {
            double bytes = group.Last().WriteBytes.Value - group.First().WriteBytes.Value;
            if (bytes < 0) continue;
            if (i > 0) Check(!points[i++].IsDefined(), "相邻日期不能连线");
            var start = points[i++];
            var end = points[i++];
            Check(start.X == DateTimeAxis.ToDouble(group.Key) && end.X == DateTimeAxis.ToDouble(group.Key.AddDays(1))
                && start.Y == end.Y && start.Y == bytes / DailyExporter.GbDivisor, "每日写入应为当日零点至次日零点的水平线");
        }
        Check(i == points.Count, "无记录或计数重置的日期不应绘制横线");
    }

    static void CheckPointSelection(ChartWindow win, PlotModel[] models, double gap)
    {
        string Text(string name) => ((TextBlock)win.FindName(name)).Text;
        string Tag(string name) => ((ContentControl)win.FindName(name)).Tag?.ToString();
        double selectedTime = DateTimeAxis.ToDouble(DateTime.Today.AddDays(-2).AddHours(23.5));
        var daily = models[^1];
        double Temperature(PlotModel m) => Points(m).Single(p => p.X == selectedTime).Y;
        Check(Text("CpuName") == "Renderer.exe", "打开图表时应显示最后一次采样");
        foreach (var model in models)
        {
            double value = model == daily ? 120 : Points(model).Single(p => p.X == selectedTime).Y;
            var pos = new Point(model.Axes[0].Transform(selectedTime), model.Axes[1].Transform(value));
            win.InspectPoint(model, pos, false);
            Check(Text("CpuName") == "Compiler.exe" && Text("GpuName") == "ModelViewer.exe"
                && Text("DiskName") == "Archive.exe", "悬停进程与采样点不符");
            Check(Tag("CpuTempCard") == $"{Temperature(models[1]):0.#} °C" && Tag("GpuTempCard") == $"{Temperature(models[2]):0.#} °C"
                && Tag("DailyCard") == $"{120:N2} GB", "六图悬停应显示相同时间的温度和当日写入量");
            win.InspectPoint(model, pos, true);
            Check(Text("TxtTime").StartsWith("已固定") && Text("DiskName") == "Archive.exe", "单击未固定采样");
            if (model == daily) RenderWindow(win, "selected", 1304, 802);
            win.InspectPoint(model, pos, true);
            Check(Text("CpuName") == "Renderer.exe", "再次单击同一点应恢复最新采样");
        }
        var line = models[0];
        double y = line.PlotArea.Center.Y;
        win.InspectPoint(line, new Point(line.Axes[0].Transform(Points(line)[8].X), y), false);
        Check(Text("GpuName") == "未记录", "旧记录错误显示了其他点的进程");
        win.InspectPoint(line, new Point(line.Axes[0].Transform(gap), y), false);
        Check(Text("CpuName") == "—" && Text("GpuName") == "—" && Text("DiskName") == "—", "空档应清空进程名");
        win.InspectPoint(daily, new Point(daily.Axes[0].Transform(gap), daily.Axes[1].Transform(140)), false);
        Check(Tag("DailyCard") == $"{140:N2} GB" && Text("CpuName") == "—" && Text("GpuName") == "—"
            && Text("DiskName") == "—", "空档中查看每日横线应显示日总量，不应虚构进程");
    }

    // 只在内存中排版并导出窗口内容，不启动实际监控或显示窗口。
    static void RenderWindow(Window win, string name, int width, int height)
    {
        var root = (FrameworkElement)win.Content;
        var size = new Size(width, height);
        root.Width = width - root.Margin.Left - root.Margin.Right;
        root.Height = height - root.Margin.Top - root.Margin.Bottom;
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(win.Background, null, new Rect(size));
        }
        bitmap.Render(drawing);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name + ".png"));
        encoder.Save(file);
    }

    static void CheckGaps()
    {
        var records = new List<RecordEntry>();
        // 首次间隔 5 秒，中间 20 秒无采样，随后快速重启。历史采样周期优先于当前设置。
        foreach (int sec in new[] { 0, 5, 25, 30, 35, 40 })
            records.Add(new RecordEntry
            {
                Time = DateTime.Today.AddSeconds(sec), IntervalSeconds = 5, SessionId = sec < 30 ? 1 : 2,
                ReadBytes = sec * 1e9, TempC = sec == 35 ? null : 30,
                CpuTempC = sec == 35 ? null : 46.5, GpuTempC = 42.2
            });
        var charts = ChartModelBuilder.BuildCharts(records, 1800);
        Check(Points(charts.Read).Count(p => !p.IsDefined()) == 2, "长间隔或短重启未断开");
        Check(Points(charts.Temp).Count(p => !p.IsDefined()) == 3, "温度缺失时应额外断开");
        Check(Points(charts.CpuTemp).Count(p => !p.IsDefined()) == 3 && Points(charts.GpuTemp).Count(p => !p.IsDefined()) == 2,
            "CPU 缺测应单独断开，不能影响 GPU");
        Export(charts.Read, "restart");
        Export(charts.Temp, "missing");
        Check(charts.WritePie.TodayGb == null && charts.ReadPie.TodayGb == 40, "仅有读取计数时也应统计读取量");
        var single = ChartModelBuilder.BuildCharts([records[0]], 1800);
        Check(Points(single.Read).Count(p => p.IsDefined()) == 1, "单点丢失");
        Export(single.Read, "single");
        var legacy = new List<RecordEntry>
        {
            new() { Time = DateTime.Today.AddDays(-3).AddHours(9), WriteBytes = 2e9 },
            new() { Time = DateTime.Today.AddDays(-3).AddHours(20), WriteBytes = 4e9 },
            new() { Time = DateTime.Today.AddDays(-1).AddHours(9), WriteBytes = 5e9 },
            new() { Time = DateTime.Today.AddDays(-1).AddHours(20), WriteBytes = 1e9 },
            new() { Time = DateTime.Today.AddHours(10), WriteBytes = 1e9 },
            new() { Time = DateTime.Today.AddHours(13), WriteBytes = 3e9 }
        };
        var old = ChartModelBuilder.BuildCharts(legacy, 1800);
        CheckDailySegments(old.DailyWrite, legacy);
        Check(!old.CpuTemp.Series.OfType<LineSeries>().Any(s => s.Points.Count != 0)
            && !old.GpuTemp.Series.OfType<LineSeries>().Any(s => s.Points.Count != 0), "旧数据不应生成虚构温度");
    }

    static void CheckPies()
    {
        var empty = ChartModelBuilder.BuildCharts([], 1800);
        Check(empty.ReadPie.TodayGb == null && empty.WritePie.TodayGb == null, "无记录时不应显示今日读写量");
        Check(!empty.ReadPie.Model.Series.OfType<PieSeries>().Any(s => s.Slices.Count > 0), "无数据时不应绘制切片");

        var records = new List<RecordEntry>();
        for (int d = 31; d >= 0; d--)
        {
            DateTime day = DateTime.Today.AddDays(-d);
            double start = (31 - d) * 2e9;
            records.Add(new RecordEntry { Time = day, ReadBytes = start });
            records.Add(new RecordEntry { Time = day.AddMinutes(30), ReadBytes = start + (d == 0 ? 1e9 : 2e9) });
        }
        var pie = ChartModelBuilder.BuildCharts(records, 1800).ReadPie;
        var slices = pie.Model.Series.OfType<PieSeries>().Single().Slices;
        Check(slices.Count <= 30 && slices.Sum(s => s.Value) == 63 && slices.Any(s => s.Value == 1),
            "超过 30 天时应合并小项，保留今日切片和总量");
        records[^1].ReadBytes = 0;
        Check(ChartModelBuilder.BuildCharts(records, 1800).ReadPie.TodayGb == null, "计数重置时不应计算负增量");
    }
}
