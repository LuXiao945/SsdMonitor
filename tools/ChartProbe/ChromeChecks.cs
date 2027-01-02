using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using SsdMonitor;

internal static class ChromeChecks
{
    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out System.Drawing.Rectangle rect);

    internal static void Run()
    {
        var window = new MainWindow(preview: true) { ShowActivated = false, ShowInTaskbar = false };
        var buttons = (WindowButtons)window.FindName("CaptionActions");
        Button Action(string name) => (Button)buttons.FindName(name);
        void Ensure(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        void Pump()
        {
            for (int i = 0; i < 5; i++)
            {
                Thread.Sleep(25);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
        }
        void Click(string name)
        {
            Action(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        try
        {
            window.Show();
            Pump();
            var handle = new WindowInteropHelper(window).Handle;
            var root = (FrameworkElement)window.Content;
            int ScreenCoord(Point point)
            {
                var screen = root.PointToScreen(point);
                return ((int)screen.X & 65535) | ((int)screen.Y << 16);
            }
            int Hit(Point point) => (int)SendMessage(handle, 0x84, 0, ScreenCoord(point));
            int Center(FrameworkElement element) => Hit(element.TranslatePoint(
                new Point(element.ActualWidth/2,element.ActualHeight/2), root));
            foreach (var width in new[] { 980, 680 })
            {
                window.Width = width;
                Pump();
                Ensure(GetWindowRect(handle, out var bounds) &&
                    Math.Abs(root.PointToScreen(new Point()).Y - bounds.Top) <= 1, "窗口顶边仍有独立标题栏");
                Ensure(Hit(new Point(100, 30)) == 2, "标题拖动区域不可用");
                Ensure(Hit(new Point(200, 2)) == 12 && Hit(new Point(2, 180)) == 10, "顶部或左侧缩放区域不可用");
                foreach (string name in new[] { "Minimize", "Maximize", "CloseButton" })
                    Ensure(Center(Action(name)) == 1, name + " 未接收鼠标输入");
                foreach (string name in new[] { "BtnSettings", "BtnRecordNow", "CheckUpdates" })
                    Ensure(Center((Button)window.FindName(name)) == 1, name + " 未接收鼠标输入");
            }
            SendMessage(handle, 0xA3, 2, ScreenCoord(new Point(100,30)));
            Pump();
            Ensure(window.WindowState == WindowState.Maximized, "标题栏双击最大化失败");
            Click("Maximize");
            Ensure(window.WindowState == WindowState.Normal, "双击最大化后还原失败");
            Click("Maximize");
            Console.WriteLine($"最大化 {window.ActualWidth} × {window.ActualHeight}，边距 {root.Margin}");
            Ensure(window.WindowState == WindowState.Maximized && (string)Action("Maximize").ToolTip == "还原", "最大化失败");
            Click("Maximize");
            Ensure(window.WindowState == WindowState.Normal && root.Margin == default, "还原失败");
            Click("Minimize");
            Ensure(window.WindowState == WindowState.Minimized, "最小化失败");
            window.WindowState = WindowState.Normal;
            Pump();
            Click("CloseButton");
            Ensure(!window.IsVisible, "关闭失败");
            Console.WriteLine("玻璃标题栏拖动与缩放区域、菜单按钮、最大化、还原、最小化和关闭测试通过。");
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}
