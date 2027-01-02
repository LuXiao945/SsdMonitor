using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SsdMonitor;

public partial class SmartWindow : Window
{
    private readonly DiskInfo _disk;
    internal event Action<SmartDetails> Refreshed;

    internal SmartWindow(DiskInfo disk, bool preview = false)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyDarkTitleBar(this);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
        _disk = disk;
        Title = $"SMART 硬盘信息 · 磁盘 {disk.DriveIndex}";
        Model.Text = disk.Model;
        Model.ToolTip = disk.Model;
        ShowIdentity(disk.TypeText);
        if (disk.IsNvme)
        {
            Worst.Visibility = Threshold.Visibility = Visibility.Collapsed;
            Value.Header = "读数";
            Value.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
            Raw.Header = "原始值";
            Raw.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
            Note.Text = "ID 为十六进制显示编号，悬停可查看日志字节位置。累计读写量按每数据单位 512,000 字节换算。";
        }
        else
        {
            Note.Text = "属性含义因厂商而异。悬停原始值可查看十进制数，部分原始值包含多个字段。";
        }
        if (!preview) Loaded += Reload_Click;
    }

    private void ShowIdentity(string type) =>
        Identity.Text = $"磁盘 {_disk.DriveIndex}   ·   {type}   ·   {_disk.Capacity}   ·   SN  {_disk.Serial}";

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (!Reload.IsEnabled) return;
        Reload.IsEnabled = false;
        Status.Text = "正在读取 SMART…";
        Status.Foreground = (Brush)FindResource("Muted");
        StatusDot.Fill = (Brush)FindResource("Muted");
        StatusBadge.Background = (Brush)FindResource("SurfaceElevated");
        StatusBadge.BorderBrush = (Brush)FindResource("EdgeStrong");
        var details = await Task.Run(() => SmartDetails.Read(_disk));
        if (!IsLoaded) return;
        Display(details);
        Reload.IsEnabled = true;
        Refreshed?.Invoke(details);
    }

    internal void Display(SmartDetails details)
    {
        ShowIdentity(details.TypeFor(_disk));
        Temperature.Text = details.Temp is int c ? $"{c} °C" : "—";
        Stamp.Text = details.Time.ToString("yyyy-MM-dd  HH:mm:ss");
        Status.Text = details.Status;
        bool inspect = details.Rows.Any(row => row.InspectSectorCount);
        if (inspect) Status.Text += "  ·  请留意标出的扇区计数";
        bool danger = details.Rows.Count == 0 || details.Warning == true;
        var brush = danger ? (Brush)FindResource("Danger")
            : inspect ? (Brush)FindResource("Warning")
            : details.Warning == false ? (Brush)FindResource("MetricRead")
            : (Brush)FindResource("Muted");
        Status.Foreground = brush;
        StatusDot.Fill = brush;
        StatusBadge.Background = (Brush)FindResource(danger ? "DangerSoft" : inspect ? "WarningSoft" : details.Warning == false ? "SuccessSoft" : "SurfaceElevated");
        StatusBadge.BorderBrush = danger ? (Brush)new BrushConverter().ConvertFromString("#72FF9696")
            : inspect ? (Brush)new BrushConverter().ConvertFromString("#72FCD276")
            : details.Warning == false ? (Brush)new BrushConverter().ConvertFromString("#6C6EEBA8")
            : (Brush)FindResource("GlassBorderSoft");
        Table.ItemsSource = details.Rows;
        EmptyState.Visibility = details.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
