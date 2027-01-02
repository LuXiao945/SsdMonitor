using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Wpf;

namespace SsdMonitor;

public partial class ChartWindow : Window
{
    private readonly DiskInfo _disk;
    private readonly DispatcherTimer _autoRefresh = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly CheckBox[] _filters;
    private readonly ContentControl[] _cards;
    private ChartModelBuilder.HistoryCharts _charts;
    private DateTime? _pinned;
    private readonly DispatcherTimer _writerDelay = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private readonly Dictionary<(DateTime Start, DateTime End), (string File, string Disk)> _rankings = new();
    private RecordEntry _writerPoint;
    private bool _readingWriters, _closed;
    public TranslateTransform CursorPosition { get; } = new(-2, 0);

    public ChartWindow(DiskInfo disk)
    {
        _disk = disk;
        InitializeComponent();
        WindowChromeHelper.ApplyGlassChrome(this);
        Title = $"历史图表 - {disk.Model}";
        DiskTitle.Text = disk.Model;
        _filters = [ChkTemp, ChkCpu, ChkGpu, ChkWrite, ChkRead, ChkDaily];
        _cards = [TempCard, CpuTempCard, GpuTempCard, WriteCard, ReadCard, DailyCard];
        foreach (var filter in _filters)
        {
            filter.Checked += OnMetricChanged;
            filter.Unchecked += OnMetricChanged;
        }

        _autoRefresh.Tick += (_, _) => Refresh(keepView: true);
        _autoRefresh.Start();
        _writerDelay.Tick += LoadWriters;
        Closed += (_, _) => { _closed = true; _autoRefresh.Stop(); _writerDelay.Stop(); };
        SizeChanged += (_, _) => ShowLatest();
        Refresh();
    }

    private void OnRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filters != null) Refresh();
    }

    private void OnMetricChanged(object sender, RoutedEventArgs e)
    {
        UpdateTrends();
        ShowLatest();
    }

    private void UpdateTrends()
    {
        if (_charts == null) return;
        // 所有分图仍然有独立且同步的时间轴，只在最下方标注日期，给曲线留出高度。
        int last = Array.FindLastIndex(_filters, f => f.IsChecked == true);
        TxtChoose.Visibility = last < 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < _cards.Length; i++)
        {
            _cards[i].Visibility = _filters[i].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            var model = _charts.Trends[i];
            model.Axes[0].TextColor = i == last ? model.TextColor : OxyColors.Transparent;
            model.PlotMargins = new OxyThickness(40, 10, 74, i == last ? 26 : 8);
            model.InvalidatePlot(false);
        }
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        ShowLatest();
        _charts?.Timeline.SetView(null);
    }

    private void Refresh(bool keepView = false)
    {
        try
        {
            var settings = App.Settings;
            string range = (Ranges.SelectedItem as ListBoxItem)?.Content?.ToString() ?? ChartModelBuilder.Range7Days;
            var records = ChartModelBuilder.LoadRangeRecords(settings.DataPath, _disk.Serial, range);
            var charts = ChartModelBuilder.BuildCharts(records, settings.IntervalSeconds);
            if (keepView && _charts?.Timeline.View is { } view) charts.Timeline.SetView(view);
            _charts = charts;
            IntervalWritersBar.Visibility = System.IO.File.Exists(IoStore.PathFor(settings))
                ? Visibility.Visible : Visibility.Collapsed;
            _writerDelay.Stop();
            _writerPoint = null;
            _rankings.Clear();
            DataContext = charts;
            UpdateTrends();
            TxtSummary.Text = $"{records.Count:N0} 条采样";
            if (keepView && _pinned is DateTime time && charts.DailyWriteGb.ContainsKey(time.Date))
            {
                ShowSample(records.Find(r => r.Time == time), "已固定", time);
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (_pinned != time || _charts != charts) return;
                    var visible = charts.Trends.FirstOrDefault(m => m.PlotArea.Width > 0);
                    if (visible != null) CursorPosition.X = visible.Axes[0].Transform(DateTimeAxis.ToDouble(time));
                }));
            }
            else ShowLatest();
        }
        catch (Exception ex)
        {
            TxtSummary.Text = "图表加载失败";
            TxtSummary.ToolTip = ex.Message;
            AppLog.Post("历史图表加载失败: " + ex.Message);
        }
    }

    private void ShowLatest()
    {
        _pinned = null;
        CursorPosition.X = -2;
        var latest = _charts?.Timeline.Latest;
        ShowSample(latest, latest == null ? "该时段暂无采样" : "最新采样", latest?.Time);
    }

    private void ShowSample(RecordEntry sample, string label, DateTime? time)
    {
        TxtTime.Text = label;
        TimeValue.Text = time?.ToString("yyyy-MM-dd  HH:mm:ss") ?? "—";
        TempCard.Tag = Temperature(sample?.TempC);
        CpuTempCard.Tag = Temperature(sample?.CpuTempC);
        GpuTempCard.Tag = Temperature(sample?.GpuTempC);
        WriteCard.Tag = Amount(sample?.WriteBytes / DailyExporter.GbDivisor);
        ReadCard.Tag = Amount(sample?.ReadBytes / DailyExporter.GbDivisor);
        DailyCard.Tag = Amount(time.HasValue ? _charts.DailyWriteGb.GetValueOrDefault(time.Value.Date) : null);
        CpuName.Text = ProcessName(sample?.Leaders?.Cpu);
        GpuName.Text = ProcessName(sample?.Leaders?.Gpu);
        DiskName.Text = ProcessName(sample?.Leaders?.Disk);
        ShowWriters(sample);
        TxtHint.Text = _pinned == null
            ? "移动鼠标对照采样值     ·     单击固定     ·     滚轮缩放     ·     右键平移"
            : "单击其他位置切换     ·     再次单击同一点或按 Esc 取消固定";

        static string Temperature(double? value) => value.HasValue ? $"{value:0.#} °C" : "—";
        static string Amount(double? gb) => gb.HasValue ? ChartModelBuilder.FormatGb(gb.Value) : "—";
        string ProcessName(string name) => sample == null ? "—" : sample.Leaders == null ? "未记录"
            : name switch { null => "不可用", "" => "空闲", _ => name };
    }

    private void ShowWriters(RecordEntry sample)
    {
        if (_closed || IntervalWritersBar.Visibility != Visibility.Visible) return;
        if (sample != null && _writerPoint == sample) return;
        _writerPoint = sample;
        _writerDelay.Stop();
        if (sample == null)
        {
            WriterPeriod.Text = "无对应采样";
            FileWriters.Text = DiskWriters.Text = "—";
            return;
        }
        var interval = _charts.Timeline.WriterInterval(sample);
        WriterPeriod.Text = $"{interval.Start:HH:mm}–{interval.End:HH:mm}";
        if (ShowCached(interval)) return;
        FileWriters.Text = DiskWriters.Text = "…";
        if (!_readingWriters) _writerDelay.Start();
    }

    private bool ShowCached((DateTime Start, DateTime End) interval)
    {
        if (!_rankings.TryGetValue(interval, out var rank)) return false;
        FileWriters.Text = rank.File;
        DiskWriters.Text = rank.Disk;
        return true;
    }

    private async void LoadWriters(object sender, EventArgs args)
    {
        _writerDelay.Stop();
        if (_closed || _readingWriters || _writerPoint == null) return;
        var sample = _writerPoint;
        var timeline = _charts.Timeline;
        var settings = App.Settings;
        var disk = IoStore.Id(_disk);
        _readingWriters = true;
        try
        {
            var batch = await Task.Run(() =>
            {
                var ranges = timeline.NearbyIntervals(sample).Distinct().OrderBy(r => r.Start).ToArray();
                var rows = IoStore.Query(settings, ranges.Min(r => r.Start), ranges.Max(r => r.End),
                    disk: disk, minutes: true);
                // 查询按分钟升序返回。相邻采样可能共用同一分钟，不能把该分钟只分给一个点。
                int first = 0;
                return ranges.ToDictionary(r => r, r =>
                {
                    while (first < rows.Count && rows[first].Time < r.Start) first++;
                    int last = first;
                    while (last < rows.Count && rows[last].Time < r.End) last++;
                    var slice = rows.GetRange(first, last - first);
                    return (TopWriters(slice, IoLayer.File), TopWriters(slice, IoLayer.Disk));
                });
            });
            if (!_closed && timeline == _charts.Timeline)
            {
                if (_rankings.Count + batch.Count > 512) _rankings.Clear();
                foreach (var item in batch) _rankings[item.Key] = item.Value;
            }
        }
        catch (Exception)
        {
            if (!_closed && timeline == _charts.Timeline && _writerPoint == sample)
            {
                FileWriters.Text = DiskWriters.Text = "进程明细读取失败";
                return;
            }
        }
        finally { _readingWriters = false; }

        // 同时最多一次查询。完成时只显示鼠标当前所在的区间，丢弃已过期的选择。
        if (!_closed && _writerPoint != null && !ShowCached(_charts.Timeline.WriterInterval(_writerPoint)))
            _writerDelay.Start();
    }

    private static string TopWriters(List<IoRow> rows, IoLayer layer)
    {
        var names = rows.Where(r => r.Layer == layer && r.Write > 0).GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name:g.Key, Amount:g.Sum(x => x.Write), Cache:g.Any(x => x.CachedWrite > 0))).OrderByDescending(p => p.Amount)
            .Take(3).Select(p => $"{p.Name} {p.Amount / 1e6:N2} MB{(p.Cache ? "（含回写估算）" : "")}").ToArray();
        return names.Length == 0 ? "无达标明细" : string.Join("  /  ", names);
    }

    private void OnChartKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _pinned == null) return;
        ShowLatest();
        e.Handled = true;
    }

    private void OnNavigate(object sender, MouseEventArgs e) => ShowLatest();

    private void OnPlotLeave(object sender, MouseEventArgs e)
    {
        if (_pinned == null) ShowLatest();
    }

    private void OnPlotMove(object sender, MouseEventArgs e)
    {
        if (_pinned != null || e.RightButton == MouseButtonState.Pressed) return;
        var plot = (PlotView)sender;
        InspectPoint(plot.Model, e.GetPosition(plot), false);
    }

    private void OnPickPoint(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var plot = (PlotView)sender;
        plot.Focus();
        InspectPoint(plot.Model, e.GetPosition(plot), true);
        e.Handled = true;
    }

    internal void InspectPoint(PlotModel model, Point pos, bool pin)
    {
        if (_charts?.Timeline.Latest == null || model == null || !model.PlotArea.Contains(pos.X, pos.Y))
        {
            ShowLatest();
            return;
        }

        var axis = (DateTimeAxis)model.Axes[0];
        double x = pos.X;
        // 每日横线是整日汇总，不能把两端的午夜当作实际采样点。
        if (pin && model != _charts.DailyWrite && model.Series.Count > 0)
        {
            var pointer = new ScreenPoint(pos.X, pos.Y);
            var hit = model.Series[0].GetNearestPoint(pointer, false);
            if (hit != null && hit.Position.DistanceTo(pointer) <= 7) x = hit.Position.X;
        }
        DateTime time = axis.ConvertToDateTime(axis.InverseTransform(x));
        var nearest = _charts.Timeline.FindSample(axis, x);
        if (time == _charts.Timeline.Latest.Time.Date.AddDays(1)) time = time.AddTicks(-1);
        if (model == _charts.DailyWrite && nearest?.Time.Date != time.Date) nearest = null;
        time = nearest?.Time ?? time;
        bool hasDaily = _charts.DailyWriteGb.GetValueOrDefault(time.Date).HasValue;
        if (pin && _pinned == time)
        {
            ShowLatest();
            return;
        }
        _pinned = pin && (nearest != null || (model == _charts.DailyWrite && hasDaily)) ? time : null;
        CursorPosition.X = nearest == null ? pos.X : axis.Transform(DateTimeAxis.ToDouble(time));
        string label = _pinned != null ? "已固定" : nearest == null ? "无采样" : "对照采样";
        ShowSample(nearest, label, time);
    }
}
