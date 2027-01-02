using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Threading;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace SsdMonitor;

public partial class IoWindow : Window
{
    private readonly List<DiskInfo> _disks;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly string[] _colors = ["#73C6FF","#68EAE0","#FFC37B","#C0B0FF","#FF98AE","#7DD3FC",
        "#FCE28D","#F0ABFC","#6EEBA8","#A5B4FC","#B0C4D8"];
    private DateTime _start, _end;
    private int _generation, _selection;
    private List<IoRow> _rows = [];
    private bool _read => Metrics.SelectedIndex == 1;
    private IoLayer Layer => (IoLayer)Math.Max(0, Layers.SelectedIndex);
    private string Disk => Drives.SelectedIndex > 0 ? IoStore.Id(_disks[Drives.SelectedIndex - 1]) : null;
    private long Amount(IoRow r) => _read ? r.Read : r.Write;
    private sealed record Rank(string Name, long Write, long Read, long Writes, long Reads, double Share,
        double ShareBarWidth, long CachedWrite, string[] Cells, Brush Brush)
    {
        public double WriteMb => Write / 1e6;
        public double ReadMb => Read / 1e6;
        public double CachedMb => CachedWrite / 1e6;
        public string ShareText => Share.ToString("P1");
    }
    private List<Rank> _ranks = [];

    public IoWindow(DiskInfo disk, List<DiskInfo> disks)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyDarkTitleBar(this);
        _disks = disks.OrderBy(d => d.DriveIndex).ToList();
        Drives.Items.Add("全部硬盘对比");
        foreach (var d in _disks) Drives.Items.Add(IoStore.Label(d));
        Drives.SelectedIndex = _disks.IndexOf(disk) + 1;
        Begin.SelectedDate = End.SelectedDate = DateTime.Today;
        Dates.Visibility = Visibility.Collapsed;
        foreach (var box in new ListBox[] { Layers, Periods }) box.SelectionChanged += (_, _) => Refresh();
        Drives.SelectionChanged += (_, _) => Refresh();
        Metrics.SelectionChanged += (_, _) => Render();
        GridRows.SelectionChanged += (_, _) => SelectProcess();
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => { _timer.Stop(); _generation++; _selection++; };
        Refresh();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (sender == RefreshButton)
        {
            RefreshButton.IsEnabled = false;
            try { await Task.Run(IoService.FlushNow); }
            finally { RefreshButton.IsEnabled = true; }
        }
        Refresh();
    }

    private async void Refresh()
    {
        int turn = ++_generation;
        _selection++;
        bool custom = Periods.SelectedIndex == 4;
        Dates.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        PeriodText.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        if (!custom)
        {
            Begin.SelectedDate = DateTime.Today.AddDays(Periods.SelectedIndex switch { 1 => -1, 2 => -6, 3 => -29, _ => 0 });
            End.SelectedDate = Periods.SelectedIndex == 1 ? Begin.SelectedDate : DateTime.Today;
        }
        if (Begin.SelectedDate is not DateTime from || End.SelectedDate is not DateTime to ||
            to < from || to > DateTime.Today)
        {
            Hint.Text = "请选择有效日期，结束日期应在开始日期至今天之间。";
            Export.IsEnabled = false;
            return;
        }
        _start = from;
        _end = to.AddDays(1);
        PeriodText.Text = $"{from:yyyy-MM-dd}   —   {to:yyyy-MM-dd}";
        var settings = App.Settings;
        var disk = Disk;
        var layer = Layer;
        var end = _end;
        Export.IsEnabled = false;
        try
        {
            var (rows, lost) = await Task.Run(() => (IoStore.Query(settings, from, end, layer, disk), IoStore.Lost(settings, from, end)));
            if (turn != _generation) return;
            _rows = rows;
            Render();
            Export.IsEnabled = true;
            Hint.Foreground = lost > 0 ? (Brush)FindResource("Warning") : (Brush)FindResource("Muted");
            HintBar.Background = lost > 0 ? (Brush)FindResource("WarningSoft") : Brushes.Transparent;
            HintBar.BorderBrush = lost > 0 ? (Brush)new BrushConverter().ConvertFromString("#72FCD276") : Brushes.Transparent;
            HintBar.BorderThickness = new Thickness(lost > 0 ? 1 : 0);
            string info = lost == 0 ? "" : $"⚠ 丢失 {lost:N0} 个事件，数据可能不完整   ·   ";
            Hint.Text = info + IoService.Status + "   ·   " + (layer == IoLayer.Disk
                ? "复制和回写按来源估算，回写已计入写入量。无法追溯的保留在 System。"
                : "按应用统计文件请求。跨盘复制时，源盘统计读取，目标盘统计写入。") +
                (disk == null ? " 未定位的卷单独列出。" : "");
        }
        catch (Exception ex)
        {
            if (turn != _generation) return;
            _rows = [];
            Render();
            Hint.Text = "读取统计失败 · " + ex.Message;
        }
    }

    private static string Size(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:N2} GB" :
        bytes > 0 && bytes < 10000 ? $"{bytes:N0} B" : $"{bytes / 1e6:N2} MB";

    private void Render()
    {
        string last = (GridRows.SelectedItem as Rank)?.Name;
        long total = _rows.Sum(Amount);
        string metric = _read ? "读取" : "写入";
        bool cross = Disk == null;
        RankTitle.Text = cross ? $"跨盘{metric}对比 · MB" : $"进程{metric}排行";
        TotalRead.Text = Size(_rows.Sum(r => r.Read));
        TotalWrite.Text = Size(_rows.Sum(r => r.Write));
        TotalCount.Text = _rows.Sum(r => r.Writes).ToString("N0");
        Rule.Text = $"每日写入 ≥ {App.Settings.MinDailyWriteMb:g} MB";
        var disks = _disks.Select(d => (Id: IoStore.Id(d), Title: $"磁盘 {d.DriveIndex}", Model: d.Model))
            .Concat(_rows.Where(r => !_disks.Any(d => IoStore.Id(d) == r.Disk)).Select(r => (r.Disk, r.Model, r.Model)))
            .DistinctBy(d => d.Item1).ToList();
        var grouped = _rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(Amount)).ThenBy(g => g.Key).ToList();
        double maxShare = grouped.Count > 0 && total > 0 ? (double)grouped[0].Sum(Amount) / total : 0;
        _ranks = grouped.Select((g, i) =>
            {
                var cells = cross ? disks.Select(d => g.Where(r => r.Disk == d.Item1).Sum(Amount))
                    .Select(v => v == 0 ? "—" : (v / 1e6).ToString("N2")).ToArray() : [];
                double share = total == 0 ? 0 : (double)g.Sum(Amount) / total;
                double barWidth = maxShare <= 0 ? 0 : Math.Max(2, 36 * share / maxShare);
                return new Rank(g.Key, g.Sum(r => r.Write), g.Sum(r => r.Read), g.Sum(r => r.Writes), g.Sum(r => r.Reads),
                    share, barWidth, g.Sum(r => r.CachedWrite), cells,
                    (Brush)new BrushConverter().ConvertFromString(_colors[Math.Min(i, 10)]));
            }).ToList();
        Names.Text = $"{_ranks.Count:N0} 个进程";
        GridRows.ItemsSource = null;
        GridRows.FrozenColumnCount = 0;
        GridRows.Columns.Clear();
        var rightHeader = (Style)FindResource("RightHeader");
        var leftHeader = (Style)FindResource("LeftHeader");
        var numStyle = (Style)FindResource("NumField");
        void NumColumn(string header, string field, int width, string format = null, string tip = null)
        {
            var binding = new Binding(field) { Mode = BindingMode.OneWay, StringFormat = format };
            GridRows.Columns.Add(new DataGridTextColumn
            {
                Header = tip == null ? header : new TextBlock { Text = header, ToolTip = tip },
                HeaderStyle = rightHeader,
                Binding = binding,
                Width = new DataGridLength(width),
                MinWidth = 56,
                ElementStyle = numStyle
            });
        }
        GridRows.Columns.Add(new DataGridTemplateColumn
        {
            Header = "进程",
            HeaderStyle = leftHeader,
            CellTemplate = (DataTemplate)FindResource("ProcessCell"),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 152,
        });
        if (cross)
        {
            foreach (var (d, i) in disks.Select((d, i) => (d, i))) NumColumn(d.Item2, $"Cells[{i}]", 104, tip: d.Item3);
            NumColumn("合计", _read ? "ReadMb" : "WriteMb", 110, "{0:N2}");
        }
        else
        {
            NumColumn("写入 MB", "WriteMb", 104, "{0:N2}");
            if (Layer == IoLayer.Disk)
                NumColumn("其中回写 MB", "CachedMb", 108, "{0:N2}", "根据应用写入范围与系统回写事件匹配估算，已计入写入量。");
            NumColumn("读取 MB", "ReadMb", 104, "{0:N2}");
            NumColumn("写入次数", "Writes", 90, "{0:N0}");
            NumColumn("读取次数", "Reads", 90, "{0:N0}");
        }
        GridRows.Columns.Add(new DataGridTemplateColumn
        {
            Header = "占比",
            HeaderStyle = rightHeader,
            CellTemplate = (DataTemplate)FindResource("ShareCell"),
            Width = new DataGridLength(110),
            MinWidth = 104,
        });
        GridRows.FrozenColumnCount = 1;
        GridRows.ItemsSource = _ranks;
        Empty.Visibility = _ranks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = "所选时段暂无达标进程。每分钟汇总一次。查看只读进程可将“每日最低写入”设为 0。";
        PieTitle.Text = metric + "占比 · 前十名";
        DrawPie();
        GridRows.SelectedItem = _ranks.FirstOrDefault(r => r.Name == last) ?? _ranks.FirstOrDefault();
        if (_ranks.Count == 0) SelectProcess();
    }

    private void DrawPie()
    {
        Ring.Children.Clear();
        var center = new Point(102, 102);
        double angle = -Math.PI / 2;
        const double radius = 84;
        const double gapRad = 0.022;
        int activeCount = _ranks.Take(11).Count(r => r.Share > 0);
        for (int i = 0; i <= 10; i++)
        {
            var row = _ranks.ElementAtOrDefault(i);
            if (row == null || row.Share <= 0) break;
            double share = i < 10 ? row.Share : _ranks.Skip(10).Sum(r => r.Share);
            double fullSweep = share * Math.Tau;
            double trim = activeCount > 1 ? Math.Min(gapRad, fullSweep * 0.25) : 0;
            double sweep = Math.Min(fullSweep - trim, Math.Tau - 0.00001);
            if (sweep <= 0.0005) { angle += fullSweep; continue; }
            double start = angle + trim * 0.5;
            Point At(double a) => new(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
            var figure = new PathFigure { StartPoint = At(start) };
            figure.Segments.Add(new ArcSegment(At(start + sweep), new Size(radius, radius), 0, sweep > Math.PI, SweepDirection.Clockwise, true));
            bool other = i == 10;
            var arc = new System.Windows.Shapes.Path
            {
                Data = new PathGeometry([figure]), Stroke = row.Brush, StrokeThickness = 25,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"{(other ? "其他进程" : row.Name)}   {share:P2}" + (other ? " · 转到第 11 名" : "")
            };
            arc.MouseLeftButtonDown += (_, _) => { GridRows.SelectedItem = row; GridRows.ScrollIntoView(row); };
            Ring.Children.Add(arc);
            angle += fullSweep;
        }
    }

    private async void SelectProcess()
    {
        int turn = ++_selection;
        Plot.Model = null;
        if (GridRows.SelectedItem is not Rank row)
        {
            TrendTitle.Text = "进程读写趋势";
            SliceName.Text = "暂无数据";
            SliceShare.Text = "—";
            return;
        }
        SliceName.Text = row.Name;
        SliceShare.Text = row.Share.ToString("P1");
        SliceShare.Foreground = row.Brush;
        var from = _start;
        var end = _end;
        var disk = Disk;
        var layer = Layer;
        var settings = App.Settings;
        bool minute = (end - from).TotalDays == 1 && from >= DateTime.Today.AddDays(-89);
        TrendTitle.Text = $"{row.Name}   ·   {(minute ? "每分钟" : "每日")}读写量（MB）";
        if (row.CachedWrite > 0) TrendTitle.Text += $"   ·   其中系统回写约 {Size(row.CachedWrite)}";
        try
        {
            var series = minute ? await Task.Run(() => IoStore.Query(settings, from, end, layer, disk, row.Name, true))
                : _rows.Where(r => r.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (turn != _selection) return;
            var points = series.GroupBy(r => r.Time).OrderBy(g => g.Key).ToList();
            var ink = OxyColor.Parse("#A3BDD6");
            var model = new PlotModel { PlotAreaBorderThickness = new OxyThickness(0), TextColor = ink,
                DefaultFont = "Segoe UI", DefaultFontSize = 11, PlotMargins = new OxyThickness(48, 8, 14, 24) };
            var horizontal = new DateTimeAxis { Position = AxisPosition.Bottom, StringFormat = minute ? "HH:mm" : "MM-dd",
                TextColor = ink, TickStyle = TickStyle.None, AxisTickToLabelDistance = 6,
                MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = OxyColor.FromArgb(24, 212, 236, 255),
                MinimumMajorStep = minute ? 1d/1440 : 1 };
            if (!minute || points.Count < 2)
            {
                horizontal.Minimum = DateTimeAxis.ToDouble(from) - (minute ? 0 : .5);
                horizontal.Maximum = DateTimeAxis.ToDouble(end) - (minute ? 0 : .5);
                if (!minute && (end - from).TotalDays <= 14) horizontal.MajorStep = 1;
            }
            model.Axes.Add(horizontal);
            model.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Minimum = 0, TextColor = ink,
                TickStyle = TickStyle.None, AxisTickToLabelDistance = 8, MaximumPadding = 0.14,
                MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = OxyColor.FromArgb(28, 212, 236, 255) });
            foreach (bool reading in new[] { false, true })
            {
                var line = new LineSeries { Title = reading ? "读取" : "写入",
                    Color = OxyColor.Parse(reading ? "#68EAE0" : "#73C6FF"),
                    StrokeThickness = 2.0, LineJoin = LineJoin.Round,
                    MarkerType = points.Count > 64 ? MarkerType.None : MarkerType.Circle,
                    MarkerSize = points.Count > 32 ? 2.0 : 2.8,
                    MarkerFill = OxyColor.Parse(reading ? "#68EAE0" : "#73C6FF"),
                    MarkerStroke = OxyColor.FromArgb(200, 26, 52, 80), MarkerStrokeThickness = 0.8,
                    TrackerFormatString = "{0}  {2:yyyy-MM-dd HH:mm}\n{4:0.###} MB" };
                DateTime? previous = null;
                foreach (var g in points)
                {
                    if (previous.HasValue && (g.Key - previous.Value).TotalMinutes > (minute ? 1 : 1440))
                        line.Points.Add(DataPoint.Undefined);
                    line.Points.Add(new DataPoint(DateTimeAxis.ToDouble(g.Key), g.Sum(r => reading ? r.Read : r.Write) / 1e6));
                    previous = g.Key;
                }
                model.Series.Add(line);
            }
            Plot.Model = model;
        }
        catch (Exception ex) { if (turn == _selection) Hint.Text = "趋势加载失败 · " + ex.Message; }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var s = App.Settings;
        var from = _start;
        var to = _end;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Excel 工作簿|*.xlsx",
            InitialDirectory = s.DataPath, FileName = $"进程读写分析_{from:yyyyMMdd}-{to.AddDays(-1):yyyyMMdd}.xlsx" };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        Export.IsEnabled = false;
        try
        {
            await Task.Run(() => IoStore.Export(s, from, to, path));
            Hint.Text = "报表已导出到 " + path;
        }
        catch (Exception ex) { Hint.Text = "导出失败 · " + ex.Message; }
        finally { Export.IsEnabled = true; }
    }
}
