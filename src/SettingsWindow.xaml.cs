using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SsdMonitor;

public partial class SettingsWindow : Window
{
    private readonly List<DiskSelectItem> _items = new();
    private readonly string _ignoredUpdateVersion;
    public AppSettings Result { get; private set; }

    public SettingsWindow(AppSettings settings, List<DiskInfo> allDisks)
    {
        InitializeComponent();

        // 罗列所有 SSD
        var ssds = allDisks.Where(d => d.IsSsd).ToList();
        if (ssds.Count == 0)
        {
            TxtNoSsd.Visibility = Visibility.Visible;
            DiskList.Visibility = Visibility.Collapsed;
        }
        else
        {
            foreach (var d in ssds)
                _items.Add(new DiskSelectItem
                {
                    Disk = d,
                    Selected = settings.SelectedSerials.Contains(d.Serial),
                    ShowInTaskbar = settings.TaskbarSerials.Contains(d.Serial),
                });
            DiskList.ItemsSource = _items;
        }

        TxtInterval.Text = settings.IntervalValue.ToString("0.#");
        CmbUnit.SelectedIndex = settings.IntervalUnit == "秒" ? 0 : 1;
        TxtDataPath.Text = settings.DataPath;
        ChkAutoStart.IsChecked = settings.AutoStart;
        ChkTray.IsChecked = settings.MinimizeToTray;
        ChkUpdates.IsChecked = settings.AutoCheckUpdates;
        ChkIo.IsChecked = settings.TrackIo;
        TxtMinimum.Text = settings.MinDailyWriteMb.ToString("0.######");
        _ignoredUpdateVersion = settings.IgnoredUpdateVersion;

        TxtImagePath.Text = settings.BackgroundImage;
        TxtColor.Text = settings.BackgroundColor;
        if (settings.BackgroundMode == "图片") RbImage.IsChecked = true;
        else RbColor.IsChecked = true;

        BtnUninstallBand.Visibility = Environment.OSVersion.Version.Build < 22000 && BandRegistrar.IsRegistered()
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnUninstallBand_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("卸载旧版「SSD 温度」工具栏？托盘数字和硬盘选择会保留。",
            "旧版组件", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        TrayDeskBand.Hide();
        if (!BandRegistrar.EnsureUnregistered())
        {
            MessageBox.Show("未能卸载旧版工具栏。托盘温度仍可正常使用。", "设置");
            return;
        }
        TrayDeskBand.RegistrationChanged();
        BtnUninstallBand.Visibility = Visibility.Collapsed;
    }

    private void BgMode_Changed(object sender, RoutedEventArgs e)
    {
        bool isImage = RbImage.IsChecked == true;
        ImagePanel.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
        ColorPanel.Visibility = isImage ? Visibility.Collapsed : Visibility.Visible;
        ColorPanel2.Visibility = isImage ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string color)
            TxtColor.Text = color;
    }

    private void BtnColorPicker_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var c = dlg.Color;
            TxtColor.Text = $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        }
    }

    private void BtnBrowseData_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择数据存储目录",
            InitialDirectory = Directory.Exists(TxtDataPath.Text)
                ? TxtDataPath.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) == true)
            TxtDataPath.Text = dlg.FolderName;
    }

    private void BtnBrowseImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择背景图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtImagePath.Text = dlg.FileName;
            TxtImageHint.Text = "提示: 保存后主界面立即应用该背景";
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.Selected).Select(i => i.Disk.Serial).ToList();
        if (_items.Count > 0 && selected.Count == 0)
        {
            MessageBox.Show("请至少选择一块需要记录的硬盘。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!double.TryParse(TxtInterval.Text.Trim(), out double interval) || interval <= 0)
        {
            MessageBox.Show("记录间隔请输入大于 0 的数字。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string unit = CmbUnit.SelectedIndex == 0 ? "秒" : "分钟";
        double seconds = unit == "秒" ? interval : interval * 60;
        if (seconds < 5)
        {
            MessageBox.Show("记录间隔最小为 5 秒。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!double.TryParse(TxtMinimum.Text.Trim(), out double minimum) ||
            !double.IsFinite(minimum) || minimum < 0 || minimum > 1e9)
        {
            MessageBox.Show("最低写入量请输入 0 至 1,000,000,000 之间的数字，单位为 MB。", "设置");
            return;
        }
        string dataPath = TxtDataPath.Text.Trim();
        if (string.IsNullOrEmpty(dataPath))
        {
            MessageBox.Show("请填写文件存储路径。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(dataPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法使用该存储路径: " + ex.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string bgColor = TxtColor.Text.Trim();
        try
        {
            _ = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(bgColor);
        }
        catch
        {
            MessageBox.Show("背景颜色格式无效，请使用 #AARRGGBB 格式。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string bgImage = TxtImagePath.Text.Trim();
        if (RbImage.IsChecked == true && !string.IsNullOrEmpty(bgImage) && !File.Exists(bgImage))
        {
            MessageBox.Show("背景图片文件不存在。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Result = new AppSettings
        {
            SelectedSerials = selected,
            TaskbarSerials = _items.Where(i => i.ShowInTaskbar).Select(i => i.Disk.Serial).ToList(),
            IntervalValue = interval,
            IntervalUnit = unit,
            DataPath = dataPath,
            AutoStart = ChkAutoStart.IsChecked == true,
            MinimizeToTray = ChkTray.IsChecked == true,
            AutoCheckUpdates = ChkUpdates.IsChecked == true,
            TrackIo = ChkIo.IsChecked == true,
            MinDailyWriteMb = minimum,
            IgnoredUpdateVersion = _ignoredUpdateVersion,
            BackgroundMode = RbImage.IsChecked == true ? "图片" : "纯色",
            BackgroundColor = bgColor,
            BackgroundImage = bgImage,
        };
        DialogResult = true;
        Close();
    }

    public class DiskSelectItem
    {
        public DiskInfo Disk { get; set; }
        public bool Selected { get; set; }
        public bool ShowInTaskbar { get; set; }
        public string Text => $"{Disk.Model}\n序列号: {Disk.Serial}（{Disk.TypeText}）";
    }
}
