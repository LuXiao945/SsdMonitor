using OxyPlot;
using OxyPlot.Axes;

namespace SsdMonitor;

/// <summary>各图使用独立的 OxyPlot 轴，但共享完整时间范围和当前视区。</summary>
public sealed class ChartTimeline
{
    private readonly List<TimeAxis> _axes = new();
    private readonly IReadOnlyList<RecordEntry> _records;
    private readonly double _intervalSeconds;
    private readonly double _min, _max;
    private bool _syncing;
    public (double Min, double Max)? View { get; private set; }
    public RecordEntry Latest => _records.LastOrDefault();

    private int LowerBound(DateTime time)
    {
        int lo = 0, hi = _records.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_records[mid].Time < time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal (DateTime Start, DateTime End) WriterInterval(RecordEntry sample)
    {
        int i = LowerBound(sample.Time);
        var previous = i > 0 && !HasGap(_records[i - 1], sample) ? _records[i - 1] : sample;
        var start = new DateTime(IoStore.Minute(previous.Time) * TimeSpan.TicksPerMinute);
        var end = new DateTime(IoStore.Minute(sample.Time) * TimeSpan.TicksPerMinute);
        return (start, start == end ? end.AddMinutes(1) : end);
    }

    // 只预读附近的采样，避免查看“全部”时加载整段历史。每个区间独立判断关机断点。
    internal IEnumerable<(DateTime Start, DateTime End)> NearbyIntervals(RecordEntry sample)
    {
        int center = LowerBound(sample.Time);
        var current = WriterInterval(sample);
        for (int i = Math.Max(0, center - 64); i < Math.Min(_records.Count, center + 65); i++)
        {
            var interval = WriterInterval(_records[i]);
            if (interval.Start >= current.Start.AddHours(-1) && interval.End <= current.End.AddHours(1))
                yield return interval;
        }
    }

    internal ChartTimeline(List<RecordEntry> records, double intervalSeconds)
    {
        _records = records;
        _intervalSeconds = intervalSeconds;
        // 所有图都留出首末两个完整自然日，让写入横线的边界与其它图同一时刻对齐。
        _min = DateTimeAxis.ToDouble(records.Count == 0 ? DateTime.Today : records[0].Time.Date);
        _max = DateTimeAxis.ToDouble((records.Count == 0 ? DateTime.Today : records[^1].Time.Date).AddDays(1));
    }

    // 旧记录没有会话标记。用采样周期推断中断，允许定时器有半个周期的延迟。
    internal bool HasGap(RecordEntry previous, RecordEntry current)
    {
        double period = previous.IntervalSeconds ?? current.IntervalSeconds ?? _intervalSeconds;
        return previous.SessionId != current.SessionId ||
            (current.Time - previous.Time).TotalSeconds > period * 1.5;
    }

    /// <summary>各图按同一条原始记录对照。关机空档内只允许吸附到紧邻鼠标的端点。</summary>
    public RecordEntry FindSample(DateTimeAxis axis, double pixel)
    {
        double x = axis.InverseTransform(pixel);
        int lo = 0, hi = _records.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (DateTimeAxis.ToDouble(_records[mid].Time) < x) lo = mid + 1;
            else hi = mid;
        }

        var before = lo > 0 ? _records[lo - 1] : null;
        var after = lo < _records.Count ? _records[lo] : null;
        bool inGap = before == null || after == null || HasGap(before, after);
        double left = before == null ? double.NegativeInfinity : DateTimeAxis.ToDouble(before.Time);
        double right = after == null ? double.PositiveInfinity : DateTimeAxis.ToDouble(after.Time);
        if (left < axis.ActualMinimum) left = double.NegativeInfinity;
        if (right > axis.ActualMaximum) right = double.PositiveInfinity;
        if (!double.IsFinite(left) && !double.IsFinite(right)) return null;
        bool useLeft = x - left <= right - x;
        if (inGap && Math.Abs(axis.Transform(useLeft ? left : right) - pixel) > 5) return null;
        return useLeft ? before : after;
    }

    internal DateTimeAxis CreateAxis()
    {
        var axis = new TimeAxis(this)
        {
            Position = AxisPosition.Bottom,
            Minimum = _min, Maximum = _max,
            AbsoluteMinimum = _min, AbsoluteMaximum = _max,
            MinimumRange = Math.Min(_max - _min, 1.0 / 86400),
            IntervalLength = TickSpacing(_max - _min),
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(34, 212, 236, 255),
            TickStyle = TickStyle.None,
            AxisTickToLabelDistance = 6,
            Font = "Segoe UI",
            FontSize = 11,
        };
        _axes.Add(axis);
        return axis;
    }

    private static double TickSpacing(double days) => days is >= 5 and < 180 ? 65 : 90;

    public void SetView((double Min, double Max)? view)
    {
        if (_syncing) return;
        if (view is { } range)
        {
            double min = Math.Max(range.Min, _min), max = Math.Min(range.Max, _max);
            view = min < max && (min > _min || max < _max) ? (min, max) : null;
        }

        _syncing = true;
        try
        {
            View = view;
            foreach (var axis in _axes)
            {
                axis.IntervalLength = TickSpacing(view is { } v ? v.Max - v.Min : _max - _min);
                if (view is { } zoom) axis.Zoom(zoom.Min, zoom.Max);
                else axis.Reset();
                axis.PlotModel.InvalidatePlot(false);
            }
        }
        finally { _syncing = false; }
    }

    private sealed class TimeAxis(ChartTimeline timeline) : DateTimeAxis
    {
        protected override void OnAxisChanged(AxisChangedEventArgs args)
        {
            base.OnAxisChanged(args);
            timeline.SetView((ActualMinimum, ActualMaximum));
        }

        protected override string FormatValueOverride(double x)
        {
            double days = ActualMaximum - ActualMinimum;
            string format = days switch
            {
                < 0.00012 => "HH:mm:ss.f",
                < 0.02 => "HH:mm:ss",
                < 1 => "HH:mm",
                < 5 => "MM-dd HH:mm",
                < 180 => "MM-dd",
                _ => "yyyy-MM-dd",
            };
            return ConvertToDateTime(x).ToString(format);
        }
    }
}
