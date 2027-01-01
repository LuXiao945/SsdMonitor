using System.Numerics;
using System.Runtime.InteropServices;

namespace SsdMonitor;

/// <summary>Windows 底层接口：NVMe 健康日志读取(已在真机验证)</summary>
internal static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public byte[] AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageProtocolSpecificData
    {
        public uint ProtocolType;
        public uint DataType;
        public uint ProtocolDataRequestValue;
        public uint ProtocolDataRequestSubValue;
        public uint ProtocolDataOffset;
        public uint ProtocolDataLength;
        public uint FixedProtocolReturnData;
        public uint ProtocolDataRequestSubValue2;
        public uint ProtocolDataRequestSubValue3;
        public uint ProtocolDataRequestSubValue4;
    }

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;

    private const int PropertyStorageDeviceProtocolSpecific = 50;
    private const int PropertyStorageAdapterProtocolSpecific = 49;
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int NvmeDataTypeIdentify = 1;
    private const int NvmeLogPageHealthInfo = 0x02;
    private const int NvmeIdentifyCnsController = 1;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    // Windows 未识别介质类型时，查询 SATA 设备是否有机械寻道延迟。
    internal static bool HasSeekPenalty(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        IntPtr h = OpenDevice(path, 0);
        if (IsInvalid(h)) return false;
        try
        {
            var query = new StoragePropertyQuery { PropertyId = 7, AdditionalParameters = new byte[4] };
            int size = Marshal.SizeOf<StoragePropertyQuery>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(query, buffer, false);
                return DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, buffer, (uint)size,
                    buffer, (uint)size, out uint count, IntPtr.Zero) && count >= 9 && Marshal.ReadByte(buffer, 8) == 1;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// 读取 NVMe SMART/健康日志：温度、数据单位读、数据单位写
    /// </summary>
    public static bool ReadNvmeHealthLog(string devicePath,
        out double readBytes, out double writeBytes, out int? tempC, out string error)
        => ReadNvmeHealthLog(devicePath, out readBytes, out writeBytes, out tempC, out error, out _);

    internal static bool ReadNvmeHealthLog(string devicePath,
        out double readBytes, out double writeBytes, out int? tempC, out string error, out byte[] page)
    {
        page = null;
        readBytes = 0; writeBytes = 0; tempC = null; error = null;

        // 打开设备：普通用户可用的 0 权限句柄优先，失败再逐级提升
        IntPtr h = OpenDevice(devicePath, 0);
        if (IsInvalid(h)) h = OpenDevice(devicePath, GENERIC_READ);
        if (IsInvalid(h)) h = OpenDevice(devicePath, GENERIC_READ | GENERIC_WRITE);
        if (IsInvalid(h))
        {
            error = $"无法打开设备(错误码 {Marshal.GetLastWin32Error()})";
            return false;
        }

        try
        {
            var q = new StoragePropertyQuery
            {
                PropertyId = PropertyStorageDeviceProtocolSpecific,
                QueryType = 0,
                AdditionalParameters = new byte[4],
            };
            var p = new StorageProtocolSpecificData
            {
                ProtocolType = ProtocolTypeNvme,
                DataType = NvmeDataTypeLogPage,
                ProtocolDataRequestValue = NvmeLogPageHealthInfo,
                ProtocolDataRequestSubValue = 0,
                ProtocolDataOffset = 40,
                ProtocolDataLength = 512,
            };
            const int spdOffset = 8; // FIELD_OFFSET(STORAGE_PROPERTY_QUERY, AdditionalParameters)
            const int inSize = spdOffset + 40;
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            Marshal.StructureToPtr(q, inBuf, false);
            Marshal.StructureToPtr(p, inBuf + spdOffset, false);

            const int outSize = 4096;
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, (uint)inSize,
                outBuf, outSize, out uint returned, IntPtr.Zero);
            Marshal.FreeHGlobal(inBuf);
            if (!ok || returned < 48 + 512)
            {
                int err = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(outBuf);
                error = ok ? "SMART 日志长度不足" : $"读取 SMART 失败(错误码 {err})";
                return false;
            }

            // 输出: STORAGE_PROTOCOL_DATA_DESCRIPTOR = Version(4)+Size(4)+SPD(40)，
            // 数据在 8 + echoed.ProtocolDataOffset 处
            uint echoedOff = (uint)Marshal.ReadInt32(outBuf, 8 + 16);
            uint echoedLen = (uint)Marshal.ReadInt32(outBuf, 8 + 20);

            var candidates = new List<int>();
            if (echoedOff >= 40 && echoedOff <= outSize - 520 && echoedLen >= 512)
                candidates.Add(8 + (int)echoedOff);
            foreach (int off in new[] { 48, 56, 64, 72, 84, 92 })
                if (!candidates.Contains(off)) candidates.Add(off);

            byte[] log = new byte[512];
            foreach (int off in candidates)
            {
                if (off < 0 || off + 512 > returned || off + 512 > outSize) continue;
                Marshal.Copy(outBuf + off, log, 0, 512);
                if (!log.AsSpan().ContainsAnyExcept((byte)0)) continue;
                int tempK = BitConverter.ToUInt16(log, 1);
                int spare = log[3];
                int spareThr = log[4];
                // 校验: 温度合理且可用备用空间在有效范围
                bool tempOk = tempK == 0 || (tempK >= 200 && tempK <= 420);
                if (tempOk && spare <= 100 && spareThr <= 100)
                {
                    var unitsRead = new BigInteger(log.AsSpan(32, 16), isUnsigned: true, isBigEndian: false);
                    var unitsWritten = new BigInteger(log.AsSpan(48, 16), isUnsigned: true, isBigEndian: false);
                    readBytes = (double)unitsRead * 512000.0;   // 1 数据单位 = 512×1000 字节
                    writeBytes = (double)unitsWritten * 512000.0;
                    tempC = tempK == 0 ? null : tempK - 273;
                    page = log;
                    Marshal.FreeHGlobal(outBuf);
                    return true;
                }
            }
            Marshal.FreeHGlobal(outBuf);
            error = "返回数据格式无法识别";
            return false;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static bool IsInvalid(IntPtr h) => h == IntPtr.Zero || h == (IntPtr)(-1);

    /// <summary>
    /// 读取 NVMe Identify Controller 的 SN 字段(真实序列号，与 CrystalDiskInfo 等工具显示一致)。
    /// 注意: Identify Controller 是控制器级查询，必须用 StorageAdapterProtocolSpecificProperty(49)；
    /// 设备/命名空间级(50)对 CNS=1 会返回无效数据。普通用户权限即可读取。
    /// </summary>
    public static bool ReadNvmeSerial(string devicePath, out string serial)
    {
        serial = null;
        if (string.IsNullOrEmpty(devicePath)) return false;
        IntPtr h = OpenDevice(devicePath, 0);
        if (IsInvalid(h)) h = OpenDevice(devicePath, GENERIC_READ);
        if (IsInvalid(h)) return false;
        try
        {
            var q = new StoragePropertyQuery
            {
                PropertyId = (uint)PropertyStorageAdapterProtocolSpecific,
                QueryType = 0,
                AdditionalParameters = new byte[4],
            };
            var p = new StorageProtocolSpecificData
            {
                ProtocolType = ProtocolTypeNvme,
                DataType = NvmeDataTypeIdentify,
                ProtocolDataRequestValue = NvmeIdentifyCnsController,
                ProtocolDataRequestSubValue = 0,
                ProtocolDataOffset = 40,
                ProtocolDataLength = 4096,
            };
            const int spdOffset = 8; // FIELD_OFFSET(STORAGE_PROPERTY_QUERY, AdditionalParameters)
            const int inSize = spdOffset + 40;
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            Marshal.StructureToPtr(q, inBuf, false);
            Marshal.StructureToPtr(p, inBuf + spdOffset, false);

            const int outSize = 8192;
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, (uint)inSize,
                outBuf, outSize, out uint returned, IntPtr.Zero);
            Marshal.FreeHGlobal(inBuf);
            try
            {
                if (!ok) return false;
                // 输出: Version(4)+Size(4)+SPD(40)，Identify 数据在 8 + echoed.ProtocolDataOffset 处
                uint echoedOff = (uint)Marshal.ReadInt32(outBuf, 8 + 16);
                if (echoedOff < 40) return false;
                int dataOff = 8 + (int)echoedOff;
                if (dataOff + 24 > outSize) return false;

                // Identify Controller 结构: SN 字段在偏移 4，长度 20 字节 ASCII
                byte[] snBytes = new byte[20];
                Marshal.Copy(outBuf + dataOff + 4, snBytes, 0, 20);
                var sb = new System.Text.StringBuilder();
                foreach (byte b in snBytes)
                {
                    if (b == 0) break;
                    sb.Append((char)b);
                }
                string s = sb.ToString().Trim();
                if (s.Length < 4) return false;
                foreach (char c in s)
                    if (c < 0x20 || c > 0x7E) return false;
                serial = s;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(outBuf);
            }
        }
        catch { return false; }
        finally { CloseHandle(h); }
    }

    private static IntPtr OpenDevice(string path, uint access)
        => CreateFile(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
}
