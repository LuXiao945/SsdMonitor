using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using SsdMonitor;

internal static class TrayChecks
{
    private static DiskInfo Disk(int index) => new()
    {
        DriveIndex = index, MediaType = 4, Serial = $"SIMULATED_{index}", Model = "SSD 图标测试 " + index
    };

    public static void RenderPreview()
    {
        int?[] values = [31, 23, 25, 24, 47, 59, 68, 100, null];
        using var output = new Bitmap(360, 144);
        using var g = Graphics.FromImage(output);
        using var light = new SolidBrush(Color.FromArgb(242, 244, 247));
        g.Clear(Color.FromArgb(37, 40, 46));
        g.FillRectangle(light, 0, 72, 360, 72);
        for (int row = 0; row < 4; row++)
        for (int i = 0; i < values.Length; i++)
        {
            int size = row % 2 == 0 ? 16 : 24;
            using var bitmap = DiskTrayIcon.Render(size, i, values[i], row >= 2);
            if (bitmap.GetPixel(0, 0).A != 0 ||
                Enumerable.Range(0, size * size).Any(k => bitmap.GetPixel(k % size, k / size).A is > 0 and < 255) ||
                !Enumerable.Range(0, size * size).Any(k => bitmap.GetPixel(k % size, k / size).A > 100))
                throw new InvalidOperationException("托盘数字背景或字形异常");
            g.DrawImageUnscaled(bitmap, i * 40 + 20 - size / 2, row * 36 + 18 - size / 2);
        }
        output.Save(Path.Combine(AppContext.BaseDirectory, "tray.png"), ImageFormat.Png);
        if (!DiskTrayIcon.Tooltip(Disk(1), "E", 35).Contains("E:") ||
            !DiskTrayIcon.Tooltip(Disk(1), null, null).Contains("暂无温度"))
            throw new InvalidOperationException("温度提示错误");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier
    {
        public int Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }
    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Rectangle rect);

    private static bool Exists(Guid guid)
    {
        var id = new Identifier { Size = Marshal.SizeOf<Identifier>(), Guid = guid };
        return Shell_NotifyIconGetRect(ref id, out _) >= 0;
    }

    public static void TestShell()
    {
        using var window = new HwndSource(new HwndSourceParameters("SSD Tray Test") { WindowStyle = 0 });
        using var first = new DiskTrayIcon(window.Handle, Disk(0));
        using var second = new DiskTrayIcon(window.Handle, Disk(1));
        if (first.Identity == second.Identity) throw new InvalidOperationException("图标 ID 冲突");
        first.Update(31, "C", false);
        second.Update(23, "E", false);
        if (!first.Visible || !second.Visible || !Exists(first.Identity) || !Exists(second.Identity))
            throw new InvalidOperationException("Windows 未找到两个独立的托盘图标");
        for (int i = 0; i < 10; i++) first.Update(31 + i, "C", false);
        second.Dispose();
        if (!Exists(first.Identity) || Exists(second.Identity)) throw new InvalidOperationException("移除单盘图标失败");
        first.Dispose();
        if (Exists(first.Identity)) throw new InvalidOperationException("托盘清理失败");
        Console.WriteLine("Windows 通知区域双盘创建、温度更新、单盘移除和退出清理均通过。");
    }
}
