using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace SsdMonitor;

internal sealed class DiskTray : IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource _source;
    private readonly Action _show;
    private readonly Forms.NotifyIcon _mainIcon;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, DiskTrayIcon> _icons = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, string> _letters = new();
    private Dictionary<string, int?> _values = new();
    private long _refreshLetters;
    private bool _busy, _disposed;
    private int _generation;

    internal DiskTray(HwndSource source, Forms.NotifyIcon mainIcon, Action show)
    {
        _source = source;
        _show = show;
        _mainIcon = mainIcon;
        _timer.Tick += OnTick;
        _source.AddHook(WindowMessage);
    }

    internal void SetDisks(IEnumerable<DiskInfo> disks, IEnumerable<string> serials)
    {
        var wanted = serials.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = disks.Where(d => d.IsSsd && wanted.Contains(d.Serial)).DistinctBy(d => d.Serial,
            StringComparer.OrdinalIgnoreCase).ToDictionary(d => d.Serial, StringComparer.OrdinalIgnoreCase);
        _generation++;
        foreach (string sn in _icons.Keys.ToArray())
        {
            if (selected.TryGetValue(sn, out var disk) && _icons[sn].Disk == disk) continue;
            _icons[sn].Dispose();
            _icons.Remove(sn);
            _values.Remove(sn);
        }
        foreach (var disk in selected.Values)
            if (!_icons.ContainsKey(disk.Serial)) _icons.Add(disk.Serial, new DiskTrayIcon(_source.Handle, disk));
        _refreshLetters = 0;
        _timer.IsEnabled = _icons.Count > 0;
        Refresh();
        Poll();
    }

    private nint WindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (msg == _taskbarCreated && msg != 0)
            Refresh(restore: true);
        if (msg != DiskTrayIcon.Callback) return 0;
        handled = true;
        switch ((int)lParam & 0xffff)
        {
            case 0x400: // NIN_SELECT
            case 0x401: // NIN_KEYSELECT
            case 0x405: // NIN_BALLOONUSERCLICK
            case 0x203: // WM_LBUTTONDBLCLK
                _show();
                break;
            case 0x7B: // WM_CONTEXTMENU
                SetForegroundWindow(hwnd);
                _mainIcon.ContextMenuStrip?.Show(Forms.Cursor.Position);
                break;
        }
        return 0;
    }

    private void OnTick(object sender, EventArgs args) => Poll();

    private async void Poll()
    {
        if (_disposed || _busy || _icons.Count == 0) return;
        _busy = true;
        int generation = _generation;
        var disks = _icons.Values.Select(i => i.Disk).ToArray();
        bool needLetters = Environment.TickCount64 >= _refreshLetters;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var letters = needLetters ? DiskEnumerator.GetDriveLettersByDiskIndex() : null;
                var attrs = disks.Any(d => !d.IsNvme) ? DiskEnumerator.ReadSataSmartAttributes() : null;
                var temps = new Dictionary<string, int?>();
                foreach (var disk in disks)
                {
                    try { temps[disk.Serial] = SmartReader.Read(disk, attrs).TempC; }
                    catch { temps[disk.Serial] = null; }
                }
                return (temps, letters);
            });
            if (_disposed || generation != _generation) return;
            _values = snapshot.temps;
            if (snapshot.letters != null)
            {
                _letters = snapshot.letters;
                _refreshLetters = Environment.TickCount64 + 30000;
            }
            Refresh();
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _generation) return;
            _values.Clear();
            Refresh();
            AppLog.Post("托盘温度刷新失败 " + ex.Message);
        }
        finally
        {
            _busy = false;
            if (generation != _generation) Poll();
        }
    }

    private void Refresh(bool restore = false)
    {
        bool light = false;
        try
        {
            light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme", 0) is 1;
        }
        catch { }
        foreach (var icon in _icons.Values)
        {
            var disk = icon.Disk;
            try
            {
                icon.Update(_values.GetValueOrDefault(disk.Serial), _letters.GetValueOrDefault(disk.DriveIndex), light, restore);
            }
            catch (Exception ex)
            {
                icon.Dispose();
                AppLog.Post($"磁盘 {disk.DriveIndex} 的温度图标不可用 " + ex.Message);
            }
        }
        // 数字图标提供相同的菜单。没有可用温度图标时保留主图标作为入口。
        _mainIcon.Visible = !_icons.Values.Any(i => i.Visible);
    }

    internal void NotifyUpdate(string version)
    {
        if (_disposed) return;
        const string title = "SSD 硬盘监测";
        string text = $"发现新版本 v{version}，点击查看或忽略此版本。";
        if (_mainIcon.Visible)
            _mainIcon.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.Info);
        else
            _icons.Values.FirstOrDefault(icon => icon.Visible)?.Notify(title, text);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        if (!_source.IsDisposed) _source.RemoveHook(WindowMessage);
        foreach (var icon in _icons.Values) icon.Dispose();
        _icons.Clear();
    }
}
