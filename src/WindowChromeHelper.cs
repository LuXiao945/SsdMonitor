using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SsdMonitor;

/// <summary>为 WPF 窗口启用 Windows 10/11 深色标题栏与圆角外观，失败时静默回退。</summary>
internal static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int DwmwaCaptionColor = 35;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static void ApplyDarkTitleBar(Window window, int captionColorBgr = 0x00452C16)
    {
        if (window == null) return;
        if (PresentationSource.FromVisual(window) is HwndSource source)
        {
            Apply(source.Handle, captionColorBgr);
            return;
        }
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero) Apply(hwnd, captionColorBgr);
        };
    }

    private static void Apply(IntPtr hwnd, int captionColorBgr)
    {
        try
        {
            int useDark = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));

            int corner = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

            // COLORREF 格式: 0x00BBGGRR，与顶部工具栏 #0F131B 对齐
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColorBgr, sizeof(int));
        }
        catch { }
    }
}
