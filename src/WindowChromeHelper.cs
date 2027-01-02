using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;

namespace SsdMonitor;

/// <summary>把玻璃工具栏作为系统标题栏，保留拖动、双击、系统菜单及边框缩放。</summary>
internal static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static void ApplyGlassChrome(Window window)
    {
        bool fixedSize = window.ResizeMode == ResizeMode.NoResize;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = fixedSize ? 44 : 50,
            ResizeBorderThickness = new Thickness(fixedSize ? 0 : 6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero) Apply(hwnd);
        };
        if (fixedSize) return;
        // 最大化时系统的不可见缩放边框可能伸出当前显示器工作区。
        void FitWorkArea()
        {
            if (window.Content is not FrameworkElement root) return;
            if (window.WindowState != WindowState.Maximized) { root.Margin = default; return; }
            if (PresentationSource.FromVisual(window) is not HwndSource source) return;
            var area = System.Windows.Forms.Screen.FromHandle(source.Handle).WorkingArea;
            var top = window.PointFromScreen(new Point(area.Left, area.Top));
            var bottom = window.PointFromScreen(new Point(area.Right, area.Bottom));
            static double Inset(double d) => d is > 0 and <= 32 ? Math.Round(d) : 0;
            root.Margin = new Thickness(Inset(top.X), Inset(top.Y),
                Inset(window.ActualWidth - bottom.X), Inset(window.ActualHeight - bottom.Y));
        }
        window.StateChanged += (_, _) => FitWorkArea();
        window.SizeChanged += (_, _) => FitWorkArea();
        window.LocationChanged += (_, _) => { if (window.WindowState == WindowState.Maximized) FitWorkArea(); };
    }

    private static void Apply(IntPtr hwnd)
    {
        try
        {
            int useDark = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));

            int corner = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
        }
        catch { }
    }
}
