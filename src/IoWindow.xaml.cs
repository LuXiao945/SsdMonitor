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
    private readonly string[] _colors = ["#69B3FF","#54DEC5","#FFB566","#B49CFF","#FF859A","#62D3F5",
        "#D7CB70","#E29CF0","#97DE92","#7294ED","#74839A"];
    private DateTime _start, _end;
    private int _generation, _selection;
    private List<IoRow> _rows = [];
    private bool _read => Metrics.SelectedIndex == 1;
    private IoLayer Layer => (IoLayer)Math.Max(0, Layers.SelectedIndex);
    private string Disk => Drives.SelectedIndex > 0 ? IoStore.Id(_disks[Drives.SelectedIndex - 1]) : null;
    private long Amount(IoRow r) => _read ? r.Read : r.Write;
    private sealed record Rank(string Name, long Write, long Read, long Writes, long Reads, double Share,
        long CachedWrite, string[] Cells, Brush Brush)
    {
        public double WriteMb => Write / 1e6;
        public double ReadMb => Read / 1e6;
        public double CachedMb => CachedWrite / 1e6;
    }
    private List<Rank> _ranks = [];

    public IoWindow(DiskInfo disk, List<DiskInfo> disks)
    {
        InitializeComponent();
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
            Hint.Foreground = lost > 0 ? Brushes.LightSalmon : (Brush)FindResource("Muted");
            string info = lost == 0 ? "" : $"丢失 {lost:N0} 个事件，数据不完整   ·   ";
            Hint.Text = info + IoService.Status + "   ·   " + (layer == IoLayer.Disk
                ? "回写估算已包含在写入量内。无法追溯的保留在 System，查看应用写入请切换到“文件请求”。"
                : "按应用统计成功的文件请求，每分钟更新。与物理磁盘数据不能相加。") +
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
        _ranks = _rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(Amount))
            .ThenBy(g => g.Key).Select((g, i) =>
            {
                var cells = cross ? disks.Select(d => g.Where(r => r.Disk == d.Item1).Sum(Amount))
                    .Select(v => v == 0 ? "—" : (v / 1e6).ToString("N2")).ToArray() : [];
                return new Rank(g.Key, g.Sum(r => r.Write), g.Sum(r => r.Read), g.Sum(r => r.Writes), g.Sum(r => r.Reads),
                    total == 0 ? 0 : (double)g.Sum(Amount) / total, g.Sum(r => r.CachedWrite), cells,
                    (Brush)new BrushConverter().ConvertFromString(_colors[Math.Min(i, 10)]));
            }).ToList();
        Names.Text = $"{_ranks.Count:N0} 个进程";
        GridRows.ItemsSource = null;
        GridRows.FrozenColumnCount = 0;
        GridRows.Columns.Clear();
        void Column(string header, string field, int width, string format = null, string tip = null)
        {
            var binding = new Binding(field) { Mode = BindingMode.OneWay, StringFormat = format };
            GridRows.Columns.Add(new DataGridTextColumn { Header = tip == null ? header : new TextBlock { Text = header, ToolTip = tip },
                Binding = binding, Width = width == 0 ? new DataGridLength(1,DataGridLengthUnitType.Star) : new DataGridLength(width),
                MinWidth = width == 0 ? 144 : 50, ElementStyle = (Style)FindResource("Field") });
        }
        Column("进程","Name",0);
        var style = new Style(typeof(TextBlock), (Style)FindResource("Field"));
        style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding("Brush")));
        ((DataGridTextColumn)GridRows.Columns[0]).ElementStyle = style;
        if (cross)
        {
            foreach (var (d, i) in disks.Select((d, i) => (d, i))) Column(d.Item2, $"Cells[{i}]", 100, tip: d.Item3);
            Column("合计", _read ? "ReadMb" : "WriteMb", 108, "{0:N2}");
        }
        else
        {
            Column("写入 MB","WriteMb",103,"{0:N2}");
            if (Layer == IoLayer.Disk)
                Column("其中回写 MB","CachedMb",106,"{0:N2}","根据应用写入范围与系统回写事件匹配估算，已计入写入量。");
            Column("读取 MB","ReadMb",103,"{0:N2}");
            Column("写入次数","Writes",92,"{0:N0}");
            Column("读取次数","Reads",92,"{0:N0}");
        }
        Column("占比","Share",78,"{0:P1}");
        GridRows.FrozenColumnCount = 1;
        GridRows.ItemsSource = _ranks;
        Empty.Visibility = _ranks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = "所选时段暂无达标进程。每分钟汇总一次，可在设置中调低每日写入门槛。";
        PieTitle.Text = metric + "占比 · 前十名";
        DrawPie();
        GridRows.SelectedItem = _ranks.FirstOrDefault(r => r.Name == last) ?? _ranks.FirstOrDefault();
        if (_ranks.Count == 0) SelectProcess();
    }

    private void DrawPie()
    {
        Ring.Children.Clear();
        var center = new Point(101,101);
        double angle = -Math.PI / 2;
        for (int i = 0; i <= 10; i++)
        {
            var row = _ranks.ElementAtOrDefault(i);
            if (row == null || row.Share <= 0) break;
            double share = i < 10 ? row.Share : _ranks.Skip(10).Sum(r => r.Share);
            double sweep = Math.Min(share * Math.Tau, Math.Tau - 0.00001);
            Point At(double a) => new(center.X + 82 * Math.Cos(a), center.Y + 82 * Math.Sin(a));
            var figure = new PathFigure { StartPoint = At(angle) };
            figure.Segments.Add(new ArcSegment(At(angle + sweep), new Size(82,82), 0, sweep > Math.PI, SweepDirection.Clockwise, true));
            bool other = i == 10;
            var arc = new System.Windows.Shapes.Path
            {
                Data = new PathGeometry([figure]), Stroke = row.Brush, StrokeThickness = 31,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"{(other ? "其他进程" : row.Name)}   {share:P2}" + (other ? " · 转到第 11 名" : "")
            };
            arc.MouseLeftButtonDown += (_,_) => { GridRows.SelectedItem = row; GridRows.ScrollIntoView(row); };
            Ring.Children.Add(arc);
            angle += sweep;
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
            var ink = OxyColor.Parse("#AFC2DB");
            var model = new PlotModel { PlotAreaBorderThickness = new OxyThickness(0), TextColor = ink };
            var horizontal = new DateTimeAxis { Position = AxisPosition.Bottom, StringFormat = minute ? "HH:mm" : "MM-dd",
                TextColor = ink, TicklineColor = ink, MinimumMajorStep = minute ? 1d/1440 : 1 };
            if (!minute || points.Count < 2)
            {
                horizontal.Minimum = DateTimeAxis.ToDouble(from) - (minute ? 0 : .5);
                horizontal.Maximum = DateTimeAxis.ToDouble(end) - (minute ? 0 : .5);
                if (!minute && (end - from).TotalDays <= 14) horizontal.MajorStep = 1;
            }
            model.Axes.Add(horizontal);
            model.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Minimum = 0, TextColor = ink, TicklineColor = ink,
                MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = OxyColor.Parse("#28364C") });
            foreach (bool reading in new[] { false, true })
            {
                var line = new LineSeries { Title = reading ? "读取" : "写入", Color = OxyColor.Parse(reading ? "#54DEC5" : "#79B8FF"),
                    StrokeThickness = 1.8, MarkerType = MarkerType.Circle, MarkerSize = points.Count > 160 ? 1.1 : 2.6,
                    TrackerFormatString = "{0}  {2:yyyy-MM-dd HH:mm}  {4:0.###} MB" };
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
