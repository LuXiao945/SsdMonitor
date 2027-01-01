using System.Runtime.InteropServices;
using SsdMonitor;

namespace SsdBand;

/// <summary>DeskBand 的子窗口：GDI 绘制温度数字 + 盘符角标，后台轮询 SMART 与 config</summary>
public class BandWindow
{
    private const string WindowClass = "SsdBandTempWnd";
    private const uint PollTimerId = 1;
    private const int CellWidth = 38;

    private static bool _classRegistered;
    private static Native.WndProc _wndProc;

    private IntPtr _hwnd;
    private IntPtr _fontTemp;
    private IntPtr _fontBadge;
    private bool _polling;
    private GCHandle _gc;

    private readonly object _lock = new();
    private List<CellInfo> _cells = new();

    public class CellInfo
    {
        public string TempText = "--";
        public string Letter = "";
        public int Color = 0x00E0E0E0; // COLORREF(BGR)
    }

    public int CellCount { get { lock (_lock) return _cells.Count; } }

    public int DesiredWidth => Math.Max(0, CellCount * CellWidth + 6);

    /// <summary>显示宽度变化时的回调(在窗口线程调用)：通知宿主重新 GetBandInfo 并重排</summary>
    public Action OnBandInfoChanged;

    public static void Create(BandWindow owner, IntPtr parent, out IntPtr hwnd)
    {
        Register();
        IntPtr inst = Native.GetModuleHandle(null);
        owner._gc = GCHandle.Alloc(owner);
        hwnd = Native.CreateWindowEx(0, WindowClass, null,
            Native.WS_CHILD | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS,
            0, 0, 0, 0, parent, IntPtr.Zero, inst, GCHandle.ToIntPtr(owner._gc));
    }

    /// <summary>同步按 config 初始化占位格子，保证 GetBandInfo 立刻拿到正确宽度</summary>
    public void PrepareFromConfig()
    {
        try
        {
            var serials = BandConfig.ReadTaskbarSerials();
            var list = new List<CellInfo>();
            foreach (var s in serials)
                list.Add(new CellInfo { TempText = "--", Letter = "" });
            lock (_lock) _cells = list;
        }
        catch { }
    }

    public void Start(IntPtr hwnd)
    {
        _hwnd = hwnd;
        Native.SetTimer(_hwnd, new IntPtr((long)PollTimerId), 5000, IntPtr.Zero);
        TriggerPoll();
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Native.KillTimer(_hwnd, new IntPtr((long)PollTimerId));
            _hwnd = IntPtr.Zero;
        }
    }

    // ---------- 消息处理(由 WndProc 调用) ----------
    internal void HandleTimer()
    {
        TriggerPoll();
    }

    private void EnsureFonts()
    {
        if (_fontTemp == IntPtr.Zero)
            _fontTemp = Native.CreateFont(-16, 0, 0, 0, Native.FW_BOLD, 0, 0, 0, Native.DEFAULT_CHARSET, 0, 0, Native.CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        if (_fontBadge == IntPtr.Zero)
            _fontBadge = Native.CreateFont(-9, 0, 0, 0, Native.FW_BOLD, 0, 0, 0, Native.DEFAULT_CHARSET, 0, 0, Native.CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
    }

    internal void HandlePaint()
    {
        if (_hwnd == IntPtr.Zero) return;
        Native.PAINTSTRUCT ps;
        IntPtr hdc = Native.BeginPaint(_hwnd, out ps);
        if (hdc == IntPtr.Zero) return;
        try
        {
            EnsureFonts();
            Native.RECT rc;
            Native.GetClientRect(_hwnd, out rc);
            Native.DrawThemeParentBackground(_hwnd, hdc, ref rc);

            Native.SetBkMode(hdc, Native.TRANSPARENT);
            int height = rc.Bottom - rc.Top;

            List<CellInfo> cells;
            lock (_lock) cells = new List<CellInfo>(_cells);

            int x = 3;
            foreach (var c in cells)
            {
                Native.SetTextColor(hdc, c.Color);

                Native.SelectObject(hdc, _fontTemp);
                Native.SIZE sz;
                Native.GetTextExtentPoint32(hdc, c.TempText, c.TempText.Length, out sz);
                int y = (height - sz.cy) / 2;
                Native.TextOut(hdc, x, y, c.TempText, c.TempText.Length);

                if (!string.IsNullOrEmpty(c.Letter))
                {
                    Native.SelectObject(hdc, _fontBadge);
                    Native.TextOut(hdc, x + sz.cx + 1, 1, c.Letter, c.Letter.Length);
                }
                x += CellWidth;
            }
        }
        finally
        {
            Native.EndPaint(_hwnd, ref ps);
        }
    }

    internal void HandleDestroy()
    {
        Native.KillTimer(_hwnd, new IntPtr((long)PollTimerId));
        _hwnd = IntPtr.Zero;
        if (_gc.IsAllocated) _gc.Free();
    }

    // ---------- 轮询 ----------
    private void TriggerPoll()
    {
        if (_polling) return;
        _polling = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { Refresh(); }
            catch (Exception ex) { BandTrace.Log("Poll ex: " + ex); }
            finally { _polling = false; }
            try
            {
                if (_hwnd != IntPtr.Zero)
                    Native.PostMessage(_hwnd, Native.WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex) { BandTrace.Log("PostMessage ex: " + ex); }
        });
    }

    private List<DiskInfo> _disks;
    private Dictionary<int, string> _letters;
    private DateTime _lastLettersQuery = DateTime.MinValue;
    private DateTime _lastDiskQuery = DateTime.MinValue;

    private void Refresh()
    {
        var serials = BandConfig.ReadTaskbarSerials(BandConfig.ResolveConfigPath());

        // 登录时磁盘和 WMI 可能尚未就绪，不能永久缓存第一次的空结果。
        if (_disks == null || (DateTime.Now - _lastDiskQuery > TimeSpan.FromSeconds(30) &&
            serials.Any(serial => !_disks.Any(d => d.Serial == serial))))
        {
            _disks = DiskEnumerator.Enumerate();
            _lastDiskQuery = DateTime.Now;
        }

        if (_letters == null || (DateTime.Now - _lastLettersQuery) > TimeSpan.FromSeconds(30))
        {
            _letters = DiskEnumerator.GetDriveLettersByDiskIndex();
            _lastLettersQuery = DateTime.Now;
        }

        Dictionary<string, Dictionary<int, ulong>> sataAttrs = null;
        if (_disks.Any(d => !d.IsNvme))
            sataAttrs = DiskEnumerator.ReadSataSmartAttributes();

        var cells = new List<CellInfo>();
        foreach (var serial in serials)
        {
            var disk = _disks.FirstOrDefault(d => d.Serial == serial);
            if (disk == null) continue;
            var sample = SmartReader.Read(disk, sataAttrs);
            string letter = _letters.TryGetValue(disk.DriveIndex, out string l) ? l : "";
            cells.Add(new CellInfo
            {
                TempText = sample.TempC == null ? "--" : sample.TempC.Value.ToString(),
                Letter = letter,
                Color = TempColor(sample.TempC),
            });
        }
        lock (_lock)
        {
            bool countChanged = _cells.Count != cells.Count;
            _cells = cells;
            // 格子数变化 → 通知宿主重新按新宽度布局(在窗口线程里做)
            if (countChanged && _hwnd != IntPtr.Zero)
                Native.PostMessage(_hwnd, Native.WM_APP + 2, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static int TempColor(int? temp)
    {
        if (temp == null) return 0xB0B0B0;
        if (temp <= 45) return 0x9BE08B;
        if (temp <= 55) return 0x6ED8E6;
        if (temp <= 65) return 0x5EB2FF;
        return 0x6E6EFF;
    }

    // ---------- 窗口类 ----------
    private static void Register()
    {
        if (_classRegistered) return;
        _wndProc = WndProc;
        IntPtr inst = Native.GetModuleHandle(null);
        var wc = new Native.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = inst,
            hCursor = Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW),
            hbrBackground = IntPtr.Zero,
            lpszClassName = WindowClass,
        };
        Native.RegisterClassEx(ref wc);
        _classRegistered = true;
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return WndProcCore(hWnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            // 绝不能让托管异常逃出窗口过程：否则 .NET 运行时直接 FailFast 杀死宿主进程(explorer)
            BandTrace.Log("WndProc ex msg=0x" + msg.ToString("X") + ": " + ex);
            try { return Native.DefWindowProc(hWnd, msg, wParam, lParam); } catch { return IntPtr.Zero; }
        }
    }

    private static IntPtr WndProcCore(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Native.WM_NCCREATE)
        {
            var cs = (Native.CREATESTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.CREATESTRUCT));
            Native.SetWindowLongPtr(hWnd, Native.GWL_USERDATA, cs.lpCreateParams);
            return Native.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        IntPtr p = Native.GetWindowLongPtr(hWnd, Native.GWL_USERDATA);
        if (p != IntPtr.Zero)
        {
            var owner = (BandWindow)GCHandle.FromIntPtr(p).Target;
            if (owner != null)
            {
                switch (msg)
                {
                    case Native.WM_ERASEBKGND:
                        return new IntPtr(1);
                    case Native.WM_PAINT:
                        owner.HandlePaint();
                        return IntPtr.Zero;
                    case Native.WM_TIMER:
                        if (wParam.ToInt64() == PollTimerId) owner.HandleTimer();
                        return IntPtr.Zero;
                    case Native.WM_APP + 1:
                        Native.InvalidateRect(hWnd, IntPtr.Zero, false);
                        return IntPtr.Zero;
                    case Native.WM_APP + 2:
                        owner.OnBandInfoChanged?.Invoke();
                        Native.InvalidateRect(hWnd, IntPtr.Zero, false);
                        return IntPtr.Zero;
                    case Native.WM_DESTROY:
                        owner.HandleDestroy();
                        return IntPtr.Zero;
                    case Native.WM_LBUTTONDBLCLK:
                        try
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                                System.IO.Path.Combine(BandConfig.ConfigDir, "SsdMonitor.exe")) { UseShellExecute = true });
                        }
                        catch { }
                        return IntPtr.Zero;
                }
            }
        }
        return Native.DefWindowProc(hWnd, msg, wParam, lParam);
    }
}
