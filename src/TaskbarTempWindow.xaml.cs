using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SsdMonitor;

/// <summary>
/// 任务栏温度显示：仿 Core Temp，在任务栏托盘区左侧显示所选硬盘的实时温度，
/// 温度右上角为盘符角标（多盘符取字母最靠前的）。
/// </summary>
public partial class TaskbarTempWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter,
        string lpszClass, string lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    private readonly DispatcherTimer _pollTimer;    // SMART 温度刷新(5秒)
    private readonly DispatcherTimer _layoutTimer;  // 任务栏位置与置顶跟踪(1秒)
    private List<DiskInfo> _disks = new();
    private readonly Dictionary<string, int?> _temps = new();
    private Dictionary<int, string> _driveLetters = new();
    private DateTime _lastLettersQuery = DateTime.MinValue;
    private bool _polling;

    public TaskbarTempWindow()
    {
        InitializeComponent();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pollTimer.Tick += (s, e) => Poll();
        _layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _layoutTimer.Tick += (s, e) => Reposition();

        Loaded += (s, e) =>
        {
            Reposition();
            _pollTimer.Start();
            _layoutTimer.Start();
            Poll();
        };
        Closed += (s, e) =>
        {
            _pollTimer.Stop();
            _layoutTimer.Stop();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
        }
        catch { }
    }

    /// <summary>设置要显示温度的硬盘列表(空列表=不显示)</summary>
    public void SetDisks(List<DiskInfo> disks)
    {
        _disks = disks ?? new List<DiskInfo>();
        _temps.Clear();
        RefreshCells();
        Reposition();
        Poll();
    }

    /// <summary>后台读取温度与盘符</summary>
    private void Poll()
    {
        if (_polling || _disks.Count == 0) return;
        _polling = true;
        var disks = new List<DiskInfo>(_disks);
        Task.Run(() =>
        {
            try
            {
                Dictionary<int, string> letters = null;
                if ((DateTime.Now - _lastLettersQuery) > TimeSpan.FromSeconds(30))
                {
                    letters = DiskEnumerator.GetDriveLettersByDiskIndex();
                    _lastLettersQuery = DateTime.Now;
                }
                Dictionary<string, Dictionary<int, ulong>> sataAttrs =
                    disks.Any(d => !d.IsNvme) ? DiskEnumerator.ReadSataSmartAttributes() : null;

                var temps = new Dictionary<string, int?>();
                foreach (var d in disks)
                {
                    var sample = SmartReader.Read(d, sataAttrs);
                    temps[d.Serial] = sample.TempC;
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var kv in temps) _temps[kv.Key] = kv.Value;
                    if (letters != null) _driveLetters = letters;
                    if (_disks.Count > 0) RefreshCells();
                }));
            }
            catch { }
            finally { _polling = false; }
        });
    }

    /// <summary>重建温度单元格(温度数字 + 右上角盘符角标)</summary>
    private void RefreshCells()
    {
        CellsPanel.Children.Clear();
        foreach (var disk in _disks)
        {
            _temps.TryGetValue(disk.Serial, out int? temp);
            _driveLetters.TryGetValue(disk.DriveIndex, out string letter);

            var tempText = new TextBlock
            {
                Text = temp == null ? "--" : temp.Value.ToString(),
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(TempColor(temp)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var badge = new TextBlock
            {
                Text = string.IsNullOrEmpty(letter) ? "" : letter,
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -2, 0, 0),
            };
            var grid = new Grid { Margin = new Thickness(6, 1, 6, 1) };
            grid.Children.Add(tempText);
            grid.Children.Add(badge);

            var cell = new Border
            {
                Child = grid,
                Background = Brushes.Transparent,
                ToolTip = $"{disk.Model}\n盘符: {(string.IsNullOrEmpty(letter) ? "无" : letter)}\n温度: {(temp == null ? "--" : temp + "°C")}",
            };
            CellsPanel.Children.Add(cell);
        }
        UpdateLayout();
        // 数字宽度变化(如 -- 变为两位数字)后立即重新锚定位置，避免压到托盘图标
        Reposition();
    }

    private static Color TempColor(int? temp)
    {
        if (temp == null) return Color.FromRgb(0xB0, 0xB0, 0xB0);
        if (temp <= 45) return Color.FromRgb(0x8B, 0xE0, 0x9B);
        if (temp <= 55) return Color.FromRgb(0xE6, 0xD8, 0x6E);
        if (temp <= 65) return Color.FromRgb(0xFF, 0xB2, 0x5E);
        return Color.FromRgb(0xFF, 0x6E, 0x6E);
    }

    /// <summary>
    /// 定位到任务栏托盘区左侧(水平任务栏)或托盘区上方(垂直任务栏)，
    /// 并重申置顶：任务栏被点击激活后可能会升到我们上面，这里每秒把它压回去。
    /// </summary>
    private void Reposition()
    {
        try
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) { Visibility = Visibility.Hidden; return; }
            IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
            if (notify == IntPtr.Zero) { Visibility = Visibility.Hidden; return; }
            if (!GetWindowRect(tray, out RECT tb)) { Visibility = Visibility.Hidden; return; }
            if (!GetWindowRect(notify, out RECT nt)) { Visibility = Visibility.Hidden; return; }

            int screenW = GetSystemMetrics(0);
            int screenH = GetSystemMetrics(1);

            // 任务栏自动隐藏时贴到屏幕边缘，判定为不可见
            bool hidden = tb.Bottom <= 4 || tb.Top >= screenH - 4 || tb.Right <= 4 || tb.Left >= screenW - 4;
            if (hidden) { Visibility = Visibility.Hidden; return; }

            double scale = 1.0;
            try
            {
                uint dpi = GetDpiForWindow(tray);
                if (dpi >= 96) scale = dpi / 96.0;
            }
            catch { }

            double wDip = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
            double hDip = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
            if (wDip <= 0 || hDip <= 0) return;
            int wPx = (int)Math.Ceiling(wDip * scale);
            int hPx = (int)Math.Ceiling(hDip * scale);

            int x, y;
            bool horizontal = (tb.Right - tb.Left) >= (tb.Bottom - tb.Top);
            if (horizontal)
            {
                x = nt.Left - wPx;                                   // 紧贴托盘区左侧
                y = tb.Top + ((tb.Bottom - tb.Top) - hPx) / 2;       // 任务栏内垂直居中
            }
            else
            {
                x = nt.Left + ((nt.Right - nt.Left) - wPx) / 2;
                y = nt.Top - hPx;                                    // 竖排任务栏: 放在托盘区上方
            }
            if (x < tb.Left) x = tb.Left;
            if (y < 0) y = 0;
            if (x < 0) x = 0;

            Left = x / scale;
            Top = y / scale;
            if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;

            // 重申置顶(不改位置/大小/不激活)：防止被激活的任务栏盖住
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch { }
    }
}
