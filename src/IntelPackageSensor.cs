using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Microsoft.Win32.SafeHandles;

namespace SsdMonitor;

/// <summary>通过 PawnIO 官方签名模块读取 Intel 封装 DTS。只请求两个固定 MSR，不提供写入操作。</summary>
internal static class IntelPackageSensor
{
    internal const string Source = "Intel CPU 封装温度（数字温度传感器）";
    // PawnIO 2.2.0 pawnio_um.h。同步请求使用同一文件句柄，关闭时释放模块实例。
    private const uint LoadModule = (41394u << 16) | (0x821u << 2);
    private const uint Execute = (41394u << 16) | (0x841u << 2);
    private const uint TemperatureTarget = 0x1A2, PackageThermalStatus = 0x1B1;
    private static readonly Lazy<byte[]> Module = new(() =>
    {
        using var stream = typeof(IntelPackageSensor).Assembly.GetManifestResourceStream("SsdMonitor.IntelMSR.bin");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    });

    internal static bool Supported { get; } = HasPackageSensor();

    private static bool HasPackageSensor()
    {
        if (!X86Base.IsSupported) return false;
        var (max, b, c, d) = X86Base.CpuId(0, 0);
        // GenuineIntel，CPUID.06H:EAX[6] 表示支持封装热管理。
        return max >= 6 && b == 0x756E6547 && d == 0x49656E69 && c == 0x6C65746E
            && (X86Base.CpuId(6, 0).Eax & 0x40) != 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, [In] byte[] input,
        int inputSize, [Out] byte[] output, int outputSize, out int bytes, nint overlapped);

    internal static (double? Celsius, string Status) Read()
    {
        if (!Supported) return (null, "未检测到支持封装测温的 Intel 处理器");
        try
        {
            // 按官方接口要求打开设备。只连接已运行的驱动，不安装、启动或更改服务。
            using var device = CreateFile(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 7, 0, 3, 0, 0);
            if (device.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                return (null, error switch
                {
                    2 or 3 => "未检测到运行中的 PawnIO 驱动",
                    5 => "当前权限无法访问 PawnIO 驱动，需要管理员权限",
                    _ => $"无法连接 PawnIO 驱动（Windows 错误 {error}）"
                });
            }
            return Sample((uint code, byte[] input, byte[] output, out int bytes) =>
                DeviceIoControl(device, code, input, input.Length, output, output?.Length ?? 0, out bytes, 0));
        }
        catch (Exception) { return (null, "Intel 温度模块不可用"); }
    }

    internal delegate bool Transfer(uint code, byte[] input, byte[] output, out int bytes);

    internal static (double? Celsius, string Status) Sample(Transfer transfer)
    {
        if (!transfer(LoadModule, Module.Value, null, out _))
            return (null, "无法加载 IntelMSR 签名模块，请检查 PawnIO 版本");

        // 函数名占 32 字节，参数和结果都是一个小端 64 位单元。
        var request = new byte[40];
        "ioctl_read_msr"u8.CopyTo(request);
        var response = new byte[8];
        ulong? ReadRegister(uint index)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), index);
            if (!transfer(Execute, request, response, out int n) || n != response.Length) return null;
            return BinaryPrimitives.ReadUInt64LittleEndian(response);
        }

        if (ReadRegister(TemperatureTarget) is not ulong target ||
            ReadRegister(PackageThermalStatus) is not ulong thermal)
            return (null, "无法读取 Intel 封装温度寄存器");
        int tjMax = (int)((target >> 16) & 0xFF);
        int delta = (int)((thermal >> 16) & 0x7F);
        int celsius = tjMax - delta;
        if ((thermal & (1UL << 31)) == 0 || tjMax is < 50 or > 125 || celsius <= 0)
            return (null, "Intel 封装温度读数无效");
        return (celsius, Source);
    }
}
