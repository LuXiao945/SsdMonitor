using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace SsdMonitor;

public partial class MainWindow : Window
{
    private Recorder _recorder;
    private System.Windows.Forms.NotifyIcon _trayIcon;
    private System.Windows.Forms.ToolStripItem _recordMenu;
    private DiskTray _diskTray;
    private DispatcherTimer _countdownTimer;
    private bool _reallyExit;
    private Task _exports = Task.CompletedTask;
    private readonly object _refreshLock = new();

    private readonly Dictionary<DiskInfo, SmartDetails> _snapshots = new();
    private static List<DiskInfo> RecordingDisks() =>
        App.Disks.Where(d => d.IsSsd && App.Settings.SelectedSerials.Contains(d.Serial)).ToList();
    private static List<DiskInfo> SnapshotDisks() =>
        App.Disks.Except(RecordingDisks()).OrderBy(d => d.DriveIndex).ToList();

    public MainWindow() : this(preview: false) { }

    // 供图表探针在内存中排版，预览不启动监测、托盘或任务栏组件。
    internal MainWindow(bool preview)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyGlassChrome(this);
        CheckUpdates.ToolTip = $"当前版本 v{GitHubUpdates.Format(GitHubUpdates.Current)} · 检查 GitHub 正式版";
        if (preview)
        {
            Loaded -= Window_Loaded;
            Closing -= Window_Closing;
            StateChanged -= Window_StateChanged;
            return;
        }
        ApplyBackground();

        var selected = RecordingDisks();
        var preferredHeight = 345 + selected.Count * 164 + SnapshotDisks().Count * 82;
        Height = Math.Min(SystemParameters.WorkArea.Height - 20, Math.Clamp(preferredHeight, 698, 940));
        _recorder = new Recorder(App.Settings, selected);
        _recorder.Updated += OnRecorderUpdated;

        SetupTrayIcon();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (s, e) => UpdateStatusBar();
        _countdownTimer.Start();

        AppLog.Posted += OnLogPosted;
        RefreshCards();
    }

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 710;
        FolderLabel.Visibility = SettingsLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        FolderIcon.Margin = SettingsIcon.Margin = new Thickness(0, 0, compact ? 0 : 7, 0);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_diskTray != null) return;
        _recorder.Start();
        // 只隐藏旧版残留的工具栏，不更改它的注册或硬盘选择。
        if (Environment.OSVersion.Version.Build < 22000 && TrayDeskBand.IsShown()) TrayDeskBand.Hide();
        _diskTray = new DiskTray((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this),
            _trayIcon, ShowMainWindow);
        _diskTray.SetDisks(App.Disks, App.Settings.TaskbarSerials);
        QueueBackfill(RecordingDisks());
        LoadSnapshots();
        StartUpdateChecks();
    }

    private void QueueBackfill(List<DiskInfo> selected)
    {
        var settings = App.Settings;
        var pending = _exports.IsCompleted ? Task.CompletedTask : _exports;
        _exports = Task.WhenAll(pending, Task.Run(() => DailyExporter.Backfill(settings, selected)));
    }

    // ---------- 背景 ----------
    private void ApplyBackground()
    {
        var s = App.Settings;
        if (s.BackgroundMode == "图片" && !string.IsNullOrEmpty(s.BackgroundImage) && File.Exists(s.BackgroundImage))
        {
            try
            {
                var img = new BitmapImage(new Uri(s.BackgroundImage, UriKind.Absolute));
                RootGrid.Background = new ImageBrush(img)
                {
                    Stretch = Stretch.UniformToFill,
                    Opacity = 1.0,
                };
                AeroGlowLayer.Visibility = Visibility.Collapsed;
                return;
            }
            catch { }
        }
        // 默认配色自动启用 Win7 Aero 磨砂玻璃环境光背景
        string raw = (s.BackgroundColor ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(raw) || raw is "#FF0C121E" or "#FF0B0E14" or "#FF102238" or "#FF122740")
        {
            RootGrid.Background = (Brush)FindResource("AeroBackdrop");
            AeroGlowLayer.Visibility = Visibility.Visible;
            return;
        }
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(s.BackgroundColor);
            RootGrid.Background = new SolidColorBrush(color);
            AeroGlowLayer.Visibility = Visibility.Collapsed;
        }
        catch
        {
            RootGrid.Background = (Brush)FindResource("AeroBackdrop");
            AeroGlowLayer.Visibility = Visibility.Visible;
        }
    }

    // ---------- 托盘 ----------
    private void SetupTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (s, e) => ShowMainWindow());
        menu.Items.Add("监测设置", null, (s, e) =>
        {
            ShowMainWindow();
            if (IsEnabled) BtnSettings_Click(this, new RoutedEventArgs());
        });
        _recordMenu = menu.Items.Add("立即记录", null, (s, e) => _recorder.RecordNow());
        _checkMenu = menu.Items.Add("检查更新", null, (s, e) =>
        {
            ShowMainWindow();
            if (IsEnabled) CheckUpdates_Click(this, new RoutedEventArgs());
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => ExitApp());

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "SSD 硬盘监测",
            Icon = CreateTrayIcon(),
            Visible = App.Settings.TaskbarSerials.Count == 0,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (s, e) => ShowMainWindow();
        _trayIcon.BalloonTipClicked += (s, e) => ShowMainWindow();
        _trayIcon.BalloonTipTitle = "SSD 硬盘监测";
        _trayIcon.BalloonTipText = "程序已最小化到托盘，继续在后台记录硬盘数据。";
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/SsdMonitor;component/Assets/app.ico"));
            if (info?.Stream != null)
            {
                using (info.Stream)
                {
                    var size = System.Windows.Forms.SystemInformation.SmallIconSize;
                    using var icon = new Drawing.Icon(info.Stream, size);
                    return (Drawing.Icon)icon.Clone();
                }
            }
        }
        catch { }

        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(40, 138, 224));
            g.FillEllipse(bg, 2, 2, 28, 28);
            using var fg = new Drawing.SolidBrush(Drawing.Color.White);
            g.FillEllipse(fg, 9, 9, 14, 14);
            using var hole = new Drawing.SolidBrush(Drawing.Color.FromArgb(40, 138, 224));
            g.FillEllipse(hole, 14, 14, 4, 4);
        }
        IntPtr hIcon = bmp.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(hIcon).Clone(); }
        finally { DiskTrayIcon.DestroyIcon(hIcon); }
    }

    private void ShowMainWindow()
    {
        if (!IsVisible) LoadSnapshots();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ExitApp()
    {
        if (_installing) return;
        _reallyExit = true;
        Close();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_installing && !_reallyExit)
        {
            e.Cancel = true;
            return;
        }
        if (!_reallyExit && App.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (_trayIcon.Visible) _trayIcon.ShowBalloonTip(2000);
            return;
        }
        _reallyExit = true;
        _countdownTimer.Stop();
        StopUpdateChecks();
        AppLog.Posted -= OnLogPosted;
        _recorder.Updated -= OnRecorderUpdated;
        _recorder.Dispose();
        _diskTray?.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.ContextMenuStrip?.Dispose();
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && App.Settings.MinimizeToTray)
            Dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Background);
    }

    // ---------- 按钮 ----------
    private void BtnRecordNow_Click(object sender, RoutedEventArgs e) => _recorder.RecordNow();

    private void BtnOpenData_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.Settings.DataPath);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + App.Settings.DataPath + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ThemedDialog.ShowWarning("打开数据目录失败: " + ex.Message, "SSD 硬盘监测", this);
        }
    }

    // 仅查看的硬盘只在打开主界面或手动查看 SMART 时读取，不参与定时采样。
    private bool _loadingSnapshots;
    private async void LoadSnapshots()
    {
        if (_loadingSnapshots) return;
        _loadingSnapshots = true;
        try
        {
            foreach (var disk in SnapshotDisks())
            {
                var result = await Task.Run(() => SmartDetails.Read(disk));
                if (_reallyExit) return;
                UpdateSnapshot(disk, result);
            }
        }
        finally { _loadingSnapshots = false; }
    }

    private void UpdateSnapshot(DiskInfo disk, SmartDetails result)
    {
        if (RecordingDisks().Contains(disk) || (_snapshots.TryGetValue(disk, out var old) && old.Time > result.Time)) return;
        _snapshots[disk] = result;
        RefreshCards();
    }

    private void BtnAnalyze_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiskCardVm { Disk: { } disk } })
            new IoWindow(disk, App.Disks) { Owner = this }.Show();
    }

    private void BtnSmart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiskCardVm { Disk: { } disk } })
        {
            var window = new SmartWindow(disk) { Owner = this };
            window.Refreshed += result => UpdateSnapshot(disk, result);
            window.ShowDialog();
        }
    }

    private void BtnChart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DiskCardVm vm)
        {
            var disk = vm.Disk;
            if (disk != null)
            {
                var win = new ChartWindow(disk) { Owner = this };
                win.Show();
            }
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        var win = new SettingsWindow(App.Settings, App.Disks) { Owner = this };
        bool? result = win.ShowDialog();
        if (result == true)
        {
            bool wasChecking = App.Settings.AutoCheckUpdates;
            bool wasTracking = App.Settings.TrackIo;
            App.Settings = win.Result;
            SettingsService.Save(App.Settings);
            if (!wasTracking && App.Settings.TrackIo) CpuTemperatureReader.Host.Start();
            IoService.Configure(App.Settings);
            if (!wasChecking && App.Settings.AutoCheckUpdates) _ = CheckForUpdateAsync(false);
            AutoStartHelper.Apply(App.Settings.AutoStart);
            ApplyBackground();

            var selected = RecordingDisks();
            _recorder.Restart(App.Settings, selected);
            RefreshCards();
            LoadSnapshots();

            _diskTray?.SetDisks(App.Disks, App.Settings.TaskbarSerials);
            QueueBackfill(selected);
        }
    }

    // ---------- 刷新 ----------
    private void OnRecorderUpdated()
    {
        Dispatcher.BeginInvoke(new Action(RefreshCards));
    }

    private void RefreshCards()
    {
        lock (_refreshLock)
        {
            var temps = _recorder.LatestTemperatures;
            TxtCpuTemp.Text = Temperature(temps.CpuC);
            TxtCpuTemp.ToolTip = CpuTemperatureReader.Status;
            TxtGpuTemp.Text = Temperature(temps.GpuC);
            var selected = RecordingDisks();
            var vms = new List<DiskCardVm>();
            foreach (var disk in selected)
            {
                var agg = _recorder.GetDayAgg(disk.Serial);
                var last = _recorder.GetLastSample(disk.Serial);
                vms.Add(new DiskCardVm
                {
                    Disk = disk,
                    Model = disk.Model,
                    Serial = disk.Serial,
                    TypeBadge = disk.TypeText,
                    SerialText = "SN  " + disk.Serial,
                    StatusBadge = last == null ? "等待记录" : (last.Ok ? "正常" : "读取失败"),
                    StatusBrush = last == null ? new SolidColorBrush(Color.FromRgb(0xB4, 0xCC, 0xE2))
                        : (last.Ok ? new SolidColorBrush(Color.FromRgb(0x6E, 0xEB, 0xA8))
                                   : new SolidColorBrush(Color.FromRgb(0xFF, 0x96, 0x96))),
                    CurrTemp = Temperature(last?.TempC),
                    TotalWrite = last?.WriteBytes == null ? "—" : (last.WriteBytes.Value / 1e9).ToString("N2"),
                    TotalRead = last?.ReadBytes == null ? "—" : (last.ReadBytes.Value / 1e9).ToString("N2"),
                    TodayWrite = GbText(agg.FirstWrite, agg.LastWrite),
                    TodayRead = GbText(agg.FirstRead, agg.LastRead),
                    TodayMax = Temperature(agg.MaxTemp),
                    TodayMin = Temperature(agg.MinTemp),
                    ErrorText = last != null && !last.Ok ? last.Error : null,
                });
            }
            foreach (var disk in SnapshotDisks())
                vms.Add(DiskCardVm.ViewOnly(disk, _snapshots.GetValueOrDefault(disk)));
            DisksPanel.ItemsSource = vms;
            BtnRecordNow.IsEnabled = selected.Count > 0;
            _recordMenu.Enabled = selected.Count > 0;
            UpdateStatusBar();
        }
    }

    private void UpdateStatusBar()
    {
        var selected = RecordingDisks();
        string lastT = _recorder.LastTickTime?.ToString("HH:mm:ss") ?? "尚未记录";
        IoState.Text = IoService.Status;
        TxtStatus.Text = $"{selected.Count} 块 SMART   ·   间隔 {App.Settings.IntervalValue:0.#} {App.Settings.IntervalUnit}   ·   上次记录 {lastT}";
        if (_recorder.IsRunning)
        {
            var remain = _recorder.NextTickTime - DateTime.Now;
            TxtCountdown.Text = remain.TotalSeconds > 0
                ? $"下次记录  {(int)remain.TotalMinutes:00}:{remain.Seconds:00}"
                : "即将记录…";
        }
        else
        {
            TxtCountdown.Text = selected.Count == 0 ? "未选择记录盘" : "已停止";
        }
    }

    private static string Temperature(double? value) => value is double c ? $"{c:0.#} °C" : "—";

    private static string GbText(double? first, double? last)
    {
        if (first == null || last == null) return "—";
        double diff = last.Value - first.Value;
        if (diff < 0) return "—";
        return (diff / 1e9).ToString("N2");
    }

    // ---------- 日志 ----------
    private readonly Queue<string> _logQueue = new();

    private void LogToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool open = LogToggleBtn.IsChecked == true;
        LogDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        LogToggleLabel.Text = open ? "收起" : "展开";
        LogChevron.Data = Geometry.Parse(open ? "M1 3 L5 7 L9 3" : "M1 7 L5 3 L9 7");
    }

    private void OnLogPosted(string line)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _logQueue.Enqueue(line);
            while (_logQueue.Count > 400) _logQueue.Dequeue();
            LogBox.Text = string.Join(Environment.NewLine, _logQueue);
            LogPreview.Text = line;
            LogBox.ScrollToEnd();
        }));
    }
}

public class DiskCardVm
{
    public DiskInfo Disk { get; set; }
    public Visibility HistoryVisible => SnapshotText == null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SnapshotVisible => SnapshotText != null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsSnapshot => SnapshotText != null;
    public string SnapshotText { get; set; }
    public Brush IconBg => IsSnapshot ? Brush("#2CD8EEFF") : Brush("#3A58B8FF");
    public Brush IconBorder => IsSnapshot ? Brush("#44D4ECFF") : Brush("#6698D8FF");
    public Brush IconStroke => IsSnapshot ? Brush("#C8DCEF") : Brush("#E6F6FF");
    public Brush TypeBg => IsSnapshot ? Brush("#28D8EEFF") : Brush("#3058B8FF");
    public Brush TypeFg => IsSnapshot ? Brush("#D2E2F2") : Brush("#BCE4FF");
    private static Brush Brush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex);
    internal static DiskCardVm ViewOnly(DiskInfo disk, SmartDetails snapshot) => new()
    {
        Disk = disk, Model = disk.Model, Serial = disk.Serial,
        TypeBadge = snapshot?.TypeFor(disk) ?? disk.TypeText,
        SerialText = $"磁盘 {disk.DriveIndex}  ·  {disk.Capacity}  ·  SN {disk.Serial}",
        StatusBadge = "SMART 只读", StatusBrush = Brush("#C2D6EA"),
        CurrTemp = snapshot?.Temp is int c ? $"{c} °C" : "—",
        SnapshotText = snapshot == null ? "读取中" : snapshot.Rows.Count == 0 ? "暂无数据" : snapshot.Time.ToString("HH:mm:ss")
    };

    public string Model { get; set; }
    public string Serial { get; set; }
    public string TypeBadge { get; set; }
    public string SerialText { get; set; }
    public string StatusBadge { get; set; }
    public System.Windows.Media.Brush StatusBrush { get; set; }
    public string CurrTemp { get; set; }
    public string TotalWrite { get; set; }
    public string TotalRead { get; set; }
    public string TodayWrite { get; set; }
    public string TodayRead { get; set; }
    public string TodayMax { get; set; }
    public string TodayMin { get; set; }
    public string ErrorText { get; set; }
    public Visibility ErrorVisible => string.IsNullOrEmpty(ErrorText) ? Visibility.Collapsed : Visibility.Visible;
}
