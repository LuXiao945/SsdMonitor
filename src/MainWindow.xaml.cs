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
    private TaskbarTempWindow _taskbarTemp;
    private DispatcherTimer _countdownTimer;
    private bool _reallyExit;
    private readonly object _refreshLock = new();

    public MainWindow() : this(preview: false) { }

    // 供图表探针在内存中排版，预览不启动监测、托盘或任务栏组件。
    internal MainWindow(bool preview)
    {
        InitializeComponent();
        if (preview)
        {
            Loaded -= Window_Loaded;
            Closing -= Window_Closing;
            StateChanged -= Window_StateChanged;
            return;
        }
        ApplyBackground();

        var selected = App.Disks.Where(d => App.Settings.SelectedSerials.Contains(d.Serial)).ToList();
        _recorder = new Recorder(App.Settings, selected);
        _recorder.Updated += OnRecorderUpdated;

        SetupTrayIcon();
        UpdateTaskbarWindow();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (s, e) => UpdateStatusBar();
        _countdownTimer.Start();

        AppLog.Posted += OnLogPosted;
        RefreshCards();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _recorder.Start();
        Task.Run(() => DailyExporter.Backfill(App.Settings,
            App.Disks.Where(d => App.Settings.SelectedSerials.Contains(d.Serial)).ToList()));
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
                return;
            }
            catch { }
        }
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(s.BackgroundColor);
            RootGrid.Background = new SolidColorBrush(color);
        }
        catch
        {
            RootGrid.Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x12, 0x1E));
        }
    }

    // ---------- 托盘 ----------
    private void SetupTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (s, e) => ShowMainWindow());
        menu.Items.Add("立即记录", null, (s, e) => _recorder.RecordNow());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => ExitApp());

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "SSD 硬盘监测",
            Icon = CreateTrayIcon(),
            Visible = true,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (s, e) => ShowMainWindow();
        _trayIcon.BalloonTipTitle = "SSD 硬盘监测";
        _trayIcon.BalloonTipText = "程序已最小化到托盘，继续在后台记录硬盘数据。";
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(30, 60, 120));
            g.FillEllipse(bg, 2, 2, 28, 28);
            using var fg = new Drawing.SolidBrush(Drawing.Color.White);
            g.FillEllipse(fg, 9, 9, 14, 14);
            using var hole = new Drawing.SolidBrush(Drawing.Color.FromArgb(30, 60, 120));
            g.FillEllipse(hole, 14, 14, 4, 4);
        }
        IntPtr hIcon = bmp.GetHicon();
        try { return Drawing.Icon.FromHandle(hIcon); }
        catch { return Drawing.SystemIcons.Application; }
    }

    private void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ExitApp()
    {
        _reallyExit = true;
        try
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        catch { }
        Close();
    }

    private void CloseTaskbarWindow()
    {
        try
        {
            _taskbarTemp?.Close();
        }
        catch { }
        _taskbarTemp = null;
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_reallyExit)
        {
            HideTaskbarBandOnExit();
            CloseTaskbarWindow();
            try { _recorder.Dispose(); } catch { }
            return;
        }
        if (App.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(2000);
        }
        else
        {
            _reallyExit = true;
            HideTaskbarBandOnExit();
            CloseTaskbarWindow();
            try { _recorder.Dispose(); } catch { }
        }
    }

    /// <summary>退出前把任务栏工具栏「SSD 温度」取消勾选(隐藏)，避免软件关闭后工具栏继续驻留</summary>
    private void HideTaskbarBandOnExit()
    {
        try
        {
            if (IsWin10 && BandRegistrar.IsRegistered())
                TrayDeskBand.Sync(false);
        }
        catch { }
    }

    /// <summary>按当前设置同步任务栏温度显示(未开启任何硬盘时关闭该窗口)</summary>
    private static bool IsWin10 => Environment.OSVersion.Version.Build < 22000;

    private void UpdateTaskbarWindow()
    {
        var serials = App.Settings.TaskbarSerials ?? new List<string>();

        // Windows 10：使用原生任务栏工具栏(DeskBand)，由 explorer 托管并自读数据，无需悬浮窗
        if (IsWin10 && BandRegistrar.IsRegistered())
        {
            CloseTaskbarWindow();
            TrayDeskBand.Sync(serials.Count > 0);
            return;
        }

        if (serials.Count == 0)
        {
            CloseTaskbarWindow();
            return;
        }

        // 回退：悬浮窗(Win11，或 Win10 尚未注册 band 时)
        var disks = App.Disks.Where(d => serials.Contains(d.Serial)).ToList();
        if (disks.Count == 0)
        {
            CloseTaskbarWindow();
            return;
        }
        if (_taskbarTemp == null)
        {
            _taskbarTemp = new TaskbarTempWindow();
            _taskbarTemp.Show();
        }
        _taskbarTemp.SetDisks(disks);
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
            MessageBox.Show("打开数据目录失败: " + ex.Message, "SSD 硬盘监测", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnChart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DiskCardVm vm)
        {
            var disk = App.Disks.FirstOrDefault(d => d.Serial == vm.Serial);
            if (disk != null)
            {
                var win = new ChartWindow(disk) { Owner = this };
                win.Show();
            }
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(App.Settings, App.Disks) { Owner = this };
        bool? result = win.ShowDialog();
        if (result == true)
        {
            App.Settings = win.Result;
            SettingsService.Save(App.Settings);
            AutoStartHelper.Apply(App.Settings.AutoStart);
            ApplyBackground();

            var selected = App.Disks.Where(d => App.Settings.SelectedSerials.Contains(d.Serial)).ToList();
            _recorder.Restart(App.Settings, selected);
            RefreshCards();

            // Win10 首次开启任务栏显示时注册 DeskBand 组件
            if (App.Settings.TaskbarSerials.Count > 0 && IsWin10 && !BandRegistrar.IsRegistered())
            {
                if (BandRegistrar.EnsureRegistered())
                {
                    TrayDeskBand.RegistrationChanged();
                    MessageBox.Show(
                        "任务栏工具栏组件已注册。\n\nWindows 可能会弹出确认框「是否要在任务栏上显示 SSD 温度 工具栏?」，请点击「是」以完成显示。\n若没看到确认框，可右键点击任务栏空白处 → 工具栏 → 勾选「SSD 温度」。",
                        "SSD 硬盘监测", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    AppLog.Post("任务栏工具栏注册未成功，已回退为托盘区悬浮数字显示");
                }
            }

            UpdateTaskbarWindow();
            Task.Run(() => DailyExporter.Backfill(App.Settings, selected));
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
            var selected = App.Disks.Where(d => App.Settings.SelectedSerials.Contains(d.Serial)).ToList();
            var vms = new List<DiskCardVm>();
            foreach (var disk in selected)
            {
                var agg = _recorder.GetDayAgg(disk.Serial);
                var last = _recorder.GetLastSample(disk.Serial);
                vms.Add(new DiskCardVm
                {
                    Model = disk.Model,
                    Serial = disk.Serial,
                    TypeBadge = disk.TypeText,
                    SerialText = "SN  " + disk.Serial,
                    StatusBadge = last == null ? "等待记录" : (last.Ok ? "正常" : "读取失败"),
                    StatusBrush = last == null ? new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC))
                        : (last.Ok ? new SolidColorBrush(Color.FromRgb(0x7C, 0xE8, 0xA4))
                                   : new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80))),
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
            DisksPanel.ItemsSource = vms;
            UpdateStatusBar();
        }
    }

    private void UpdateStatusBar()
    {
        var selected = App.Disks.Where(d => App.Settings.SelectedSerials.Contains(d.Serial)).ToList();
        string lastT = _recorder.LastTickTime?.ToString("HH:mm:ss") ?? "尚未记录";
        TxtStatus.Text = $"{selected.Count} 块硬盘   ·   间隔 {App.Settings.IntervalValue:0.#} {App.Settings.IntervalUnit}   ·   上次记录 {lastT}";
        if (_recorder.IsRunning)
        {
            var remain = _recorder.NextTickTime - DateTime.Now;
            TxtCountdown.Text = remain.TotalSeconds > 0
                ? $"下次记录  {(int)remain.TotalMinutes:00}:{remain.Seconds:00}"
                : "即将记录…";
        }
        else
        {
            TxtCountdown.Text = "已停止";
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

    private void OnLogPosted(string line)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _logQueue.Enqueue(line);
            while (_logQueue.Count > 400) _logQueue.Dequeue();
            LogBox.Text = string.Join(Environment.NewLine, _logQueue);
            LogBox.ScrollToEnd();
        }));
    }
}

public class DiskCardVm
{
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
