using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SsdMonitor;

/// <summary>一个物理盘对应一个通知区域图标。Shell 用稳定的 GUID 记住每个图标的可见性。</summary>
internal sealed class DiskTrayIcon : IDisposable
{
    internal const int Callback = 0x8000 + 0x361;
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint ByGuid = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint command, ref IconData data);
    [DllImport("user32.dll")]
    internal static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private IconData _data;
    private (int? Value, string Tip, int Size, bool Light) _last;
    internal bool Visible { get; private set; }
    internal Guid Identity => _data.Guid;
    internal DiskInfo Disk { get; }

    internal DiskTrayIcon(nint window, DiskInfo disk)
    {
        Disk = disk;
        // Windows 将 GUID 与 EXE 路径绑定。不同位置的程序副本使用各自的标识。
        var key = $"SsdMonitor.DiskTray\0{Environment.ProcessPath}\0{disk.Serial}".ToUpperInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        _data = new IconData
        {
            Size = Marshal.SizeOf<IconData>(), Window = window, Message = Callback,
            Guid = new Guid(digest.AsSpan(0, 16)), Id = (uint)disk.DriveIndex + 1
        };
    }

    internal static string Tooltip(DiskInfo disk, string letter, int? temp)
    {
        var location = string.IsNullOrEmpty(letter) ? $"磁盘 {disk.DriveIndex}" : $"{letter}:  ·  磁盘 {disk.DriveIndex}";
        var tip = $"{location}  ·  {(temp.HasValue ? $"{temp} °C" : "暂无温度")}\n{disk.Model}";
        return tip.Length <= 127 ? tip : tip[..126] + "…";
    }

    internal static Color Ink(int index, int? temp, bool light) => (temp, light) switch
    {
        (null, _) => light ? Color.FromArgb(96, 101, 112) : Color.FromArgb(186, 196, 209),
        (> 65, _) => light ? Color.Firebrick : Color.FromArgb(255, 100, 100),
        (> 55, _) => light ? Color.FromArgb(185, 65, 0) : Color.FromArgb(255, 161, 65),
        (> 45, _) => light ? Color.FromArgb(135, 98, 0) : Color.FromArgb(255, 220, 70),
        _ => (index % 4) switch
        {
            0 => light ? Color.FromArgb(0, 95, 151) : Color.FromArgb(75, 216, 255),
            1 => light ? Color.FromArgb(0, 119, 58) : Color.FromArgb(81, 244, 128),
            2 => light ? Color.FromArgb(107, 55, 182) : Color.FromArgb(200, 160, 255),
            _ => light ? Color.FromArgb(0, 115, 108) : Color.FromArgb(76, 237, 212)
        }
    };

    // 7 × 11 点阵。直接对齐托盘的物理像素，避免小字号的半透明边缘。
    private static readonly byte[][] Digits =
    [
        [28, 62, 99, 99, 99, 99, 99, 99, 99, 62, 28],
        [12, 28, 60, 12, 12, 12, 12, 12, 12, 63, 63],
        [62, 127, 99, 3, 6, 12, 24, 48, 96, 127, 127],
        [62, 127, 99, 3, 6, 28, 6, 3, 99, 127, 62],
        [6, 14, 30, 54, 102, 102, 127, 127, 6, 6, 6],
        [127, 127, 96, 96, 126, 127, 3, 3, 99, 127, 62],
        [30, 62, 96, 96, 126, 127, 99, 99, 99, 127, 62],
        [127, 127, 3, 6, 6, 12, 12, 24, 24, 48, 48],
        [62, 127, 99, 99, 54, 28, 54, 99, 99, 127, 62],
        [62, 127, 99, 99, 99, 127, 63, 3, 3, 62, 60],
        [0, 0, 0, 0, 0, 62, 62, 0, 0, 0, 0]
    ];

    internal static Bitmap Render(int size, int index, int? temp, bool light)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var ink = Ink(index, temp, light);
        string digits = temp?.ToString(CultureInfo.InvariantCulture) ?? "--";
        // 较大的托盘直接在目标尺寸栅格化轮廓，避免放大点阵造成的阶梯。
        if (size >= 20 || digits.Length > 2)
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            using var family = new FontFamily("Segoe UI");
            using var path = new GraphicsPath();
            path.AddString(digits, family, (int)FontStyle.Bold, 64, PointF.Empty, StringFormat.GenericTypographic);
            var bounds = path.GetBounds();
            int h = (int)Math.Round(size * (temp == null ? .125 : .69));
            int w = Math.Min(size - 1, (int)Math.Round(h * bounds.Width / bounds.Height));
            float sx = w / bounds.Width, sy = h / bounds.Height;
            using var transform = new Matrix(sx, 0, 0, sy, (size - w) / 2 - bounds.X * sx, (size - h) / 2 - bounds.Y * sy);
            path.Transform(transform);
            using var brush = new SolidBrush(ink);
            graphics.FillPath(brush, path);
            return bitmap;
        }
        int gap = Math.Max(1, size / 12);
        int width = Math.Min((size * 7 + 8) / 16, (size + gap) / digits.Length - gap);
        int height = (size * 11 + 8) / 16;
        int left = (size + gap - (width + gap) * digits.Length) / 2;
        foreach (char digit in digits)
        {
            byte[] rows = Digits[digit == '-' ? 10 : digit - '0'];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int row = (2 * y + 1) * 11 / (2 * height);
                int column = (2 * x + 1) * 7 / (2 * width);
                if ((rows[row] & (64 >> column)) != 0)
                    bitmap.SetPixel(left + x, (size - height) / 2 + y, ink);
            }
            left += width + gap;
        }
        return bitmap;
    }

    internal void Update(int? temperature, string letter, bool light, bool restore = false)
    {
        int size = Math.Clamp(GetSystemMetrics(49), 16, 96); // SM_CXSMICON
        var tip = Tooltip(Disk, letter, temperature);
        var current = (temperature, tip, size, light);
        if (!restore && Visible && current == _last) return;
        using var image = Render(size, Disk.DriveIndex, temperature, light);
        _data.Icon = image.GetHicon();
        try
        {
            _data.Flags = ByGuid | 1 | 2 | 4 | 0x80; // MESSAGE | ICON | TIP | SHOWTIP
            _data.Tip = tip;
            bool updated = Visible && Shell_NotifyIconW(Modify, ref _data);
            if (!updated)
            {
                Visible = Shell_NotifyIconW(Add, ref _data) || Shell_NotifyIconW(Modify, ref _data);
                if (Visible)
                {
                    _data.Flags = ByGuid;
                    _data.Version = 4;
                    Shell_NotifyIconW(SetVersion, ref _data);
                }
            }
            _last = current;
        }
        finally
        {
            DestroyIcon(_data.Icon);
            _data.Icon = 0;
        }
    }

    internal bool Notify(string title, string message)
    {
        if (!Visible) return false;
        var notice = _data;
        notice.Flags = ByGuid | 0x10; // NIF_INFO
        notice.Title = title;
        notice.Info = message;
        notice.InfoFlags = 1; // NIIF_INFO
        return Shell_NotifyIconW(Modify, ref notice);
    }

    public void Dispose()
    {
        _data.Flags = ByGuid;
        Shell_NotifyIconW(Delete, ref _data);
        Visible = false;
    }
}
