using System;
using System.Collections.Generic;
using System.Management;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

class Program
{
    [StructLayout(LayoutKind.Sequential)]
    struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public byte[] AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StorageProtocolSpecificData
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

    [StructLayout(LayoutKind.Sequential)]
    struct StorageDeviceDescriptor
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        public byte RemovableMedia;
        public byte CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public uint BusType;
        public uint RawPropertiesLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StorageProtocolCommand
    {
        public uint Version;
        public uint Length;
        public uint ProtocolType;
        public uint Flags;
        public uint ReturnStatus;
        public uint ErrorCode;
        public uint CommandLength;
        public uint ErrorInfoLength;
        public uint DataToDeviceTransferLength;
        public uint DataFromDeviceTransferLength;
        public uint TimeOutValue;
        public uint ErrorInfoOffset;
        public uint DataToDeviceBufferOffset;
        public uint DataFromDeviceBufferOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public uint[] CommandSpecific;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NvmeCommand
    {
        public byte Opcode;
        public byte Flags;
        public ushort Cid;
        public uint Nsid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public uint[] Reserved0;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public uint[] Mptr;
        public uint Prp1;
        public uint Prp2;
        public uint Cdw10;
        public uint Cdw11;
        public uint Cdw12;
        public uint Cdw13;
        public uint Cdw14;
        public uint Cdw15;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public uint[] Reserved1;
    }

    const uint IOCTL_STORAGE_PROTOCOL_COMMAND = 0x2D14F0;
    const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint OPEN_EXISTING = 3;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_SHARE_WRITE = 2;
    const uint DIGCF_PRESENT = 0x02;
    const uint DIGCF_DEVICEINTERFACE = 0x10;
    static readonly Guid GUID_DEVINTERFACE_DISK = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData,
        ref Guid InterfaceClassGuid, uint MemberIndex, ref SpDeviceInterfaceData DeviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SpDeviceInterfaceData DeviceInterfaceData,
        IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    class Disk
    {
        public string DeviceId, FriendlyName, Serial;
        public int MediaType, BusType;
    }

    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var disks = EnumerateDisks();
        foreach (var d in disks)
        {
            Console.WriteLine($"== {d.DeviceId} | {d.FriendlyName} | serial={d.Serial} | mediaType={d.MediaType} | busType={d.BusType}");
            if (d.BusType == 17) ReadNvme(d.DeviceId);
        }

        Console.WriteLine("\n=== SetupAPI 磁盘接口路径测试 ===");
        TestInterfacePaths();

        Console.WriteLine("\n=== Win32_DiskDrive ===");
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive"))
                foreach (ManagementObject mo in s.Get())
                    Console.WriteLine($"  Index={mo["Index"]} Model={mo["Model"]} Serial={mo["SerialNumber"]} Interface={mo["InterfaceType"]} PNP={mo["PNPDeviceID"]}");
        }
        catch (Exception e) { Console.WriteLine("  Win32_DiskDrive 失败: " + e.Message); }

        Console.WriteLine("\n=== MSStorageDriver_ATAPISmartData (SATA) ===");
        try
        {
            using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM MSStorageDriver_ATAPISmartData"))
                foreach (ManagementObject mo in s.Get())
                {
                    Console.WriteLine("  InstanceName=" + mo["InstanceName"]);
                    var vs = (byte[])mo["VendorSpecific"];
                    if (vs == null || vs.Length < 362) { Console.WriteLine("   VendorSpecific 长度不足"); continue; }
                    for (int i = 0; i < 30; i++)
                    {
                        int off = 2 + i * 12;
                        int id = vs[off];
                        if (id == 0) continue;
                        ulong raw48 = 0;
                        for (int k = 5; k >= 0; k--) raw48 = (raw48 << 8) | vs[off + 5 + k];
                        Console.WriteLine($"   attr {id}: cur={vs[off + 3]} worst={vs[off + 4]} raw48={raw48}");
                    }
                }
        }
        catch (Exception e) { Console.WriteLine("  ATAPISmartData 失败: " + e.Message); }
    }

    static List<Disk> EnumerateDisks()
    {
        var list = new List<Disk>();
        using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
        {
            foreach (ManagementObject mo in searcher.Get())
            {
                string devId = (string)mo["DeviceId"];
                if (!devId.StartsWith("\\\\"))
                    devId = "\\\\.\\PhysicalDrive" + devId.Trim();
                list.Add(new Disk
                {
                    DeviceId = devId,
                    FriendlyName = (string)mo["FriendlyName"],
                    Serial = (string)mo["SerialNumber"],
                    MediaType = Convert.ToInt32(mo["MediaType"]),
                    BusType = Convert.ToInt32(mo["BusType"]),
                });
            }
        }
        return list;
    }

    static IntPtr OpenDevice(string path, uint access)
        => CreateFile(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    static bool TryReadNvmeHealth(IntPtr h, out string result)
    {
        result = null;
        // 输入: query头(8字节, AdditionalParameters偏移=8) + SPD(40字节) 从偏移8开始
        var q = new StoragePropertyQuery { PropertyId = 50, QueryType = 0, AdditionalParameters = new byte[4] };
        var p = new StorageProtocolSpecificData
        {
            ProtocolType = 3,
            DataType = 2,
            ProtocolDataRequestValue = 0x02,
            ProtocolDataRequestSubValue = 0,
            ProtocolDataOffset = 40,
            ProtocolDataLength = 512,
        };
        int qSize = 12, pSize = 40;
        const int spdOffset = 8; // FIELD_OFFSET(STORAGE_PROPERTY_QUERY, AdditionalParameters)
        IntPtr inBuf = Marshal.AllocHGlobal(spdOffset + pSize);
        Marshal.StructureToPtr(q, inBuf, false);
        Marshal.StructureToPtr(p, inBuf + spdOffset, false);

        int outSize = 4096;
        IntPtr outBuf = Marshal.AllocHGlobal(outSize);
        bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, (uint)(spdOffset + pSize),
            outBuf, (uint)outSize, out uint returned, IntPtr.Zero);
        Marshal.FreeHGlobal(inBuf);
        if (!ok)
        {
            result = $"IOCTL 失败 err={Marshal.GetLastWin32Error()}";
            Marshal.FreeHGlobal(outBuf);
            return false;
        }
        // 输出: STORAGE_PROTOCOL_DATA_DESCRIPTOR = Version(4) + Size(4) + SPD(40), 数据在 8 + echoed.ProtocolDataOffset
        uint ver = (uint)Marshal.ReadInt32(outBuf, 0);
        uint size = (uint)Marshal.ReadInt32(outBuf, 4);
        byte[] head = new byte[96];
        Marshal.Copy(outBuf, head, 0, 96);
        uint echoedOff = BitConverter.ToUInt32(head, 8 + 16); // SPD.ProtocolDataOffset at SPD+16
        uint echoedLen = BitConverter.ToUInt32(head, 8 + 20);
        string candidate = $"ver={ver} size={size} echoedOff={echoedOff} echoedLen={echoedLen} returned={returned}";
        // 尝试各种候选偏移
        foreach (int off in new int[] { (int)(8 + echoedOff), 48, 56, 64, 72, 84, 92, 8 + 40 })
        {
            if (off < 0 || off + 512 > outSize) continue;
            byte[] log = new byte[512];
            Marshal.Copy(outBuf + off, log, 0, 512);
            int tempK = BitConverter.ToUInt16(log, 1);
            var dur = ReadU128(log, 32);
            var duw = ReadU128(log, 48);
            double durGb = (double)dur * 512000.0 / 1e9;
            double duwGb = (double)duw * 512000.0 / 1e9;
            string tempStr = tempK >= 250 && tempK <= 400 ? $"{tempK - 273}°C" : $"{tempK}K(?)";
            candidate += $" | off={off}: temp={tempStr} 读={durGb:F2}GB 写={duwGb:F2}GB";
        }
        candidate += $" | head={BitConverter.ToString(head, 0, 64)}";
        result = candidate;
        Marshal.FreeHGlobal(outBuf);
        return true;
    }

    static void ReadNvme(string path)
    {
        bool forceZero = Array.IndexOf(Environment.GetCommandLineArgs(), "zero") >= 0;
        uint access = forceZero ? 0 : GENERIC_READ | GENERIC_WRITE;
        IntPtr h = OpenDevice(path, access);
        if (h == (IntPtr)(-1) || h == IntPtr.Zero) { access = GENERIC_READ; h = OpenDevice(path, access); }
        if (h == (IntPtr)(-1) || h == IntPtr.Zero) { access = 0; h = OpenDevice(path, access); }
        if (h == (IntPtr)(-1) || h == IntPtr.Zero)
        {
            Console.WriteLine($"  打开设备失败 err={Marshal.GetLastWin32Error()}");
            return;
        }
        Console.WriteLine($"  使用访问权限 0x{access:X8}");
        try
        {
            if (TryReadNvmeHealth(h, out string r))
                Console.WriteLine($"  [PhysicalDrive] OK: {r}");
            else
                Console.WriteLine($"  [PhysicalDrive] {r}");
        }
        finally { CloseHandle(h); }
    }

    static void TestInterfacePaths()
    {
        var guid = GUID_DEVINTERFACE_DISK;
        IntPtr devInfo = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == (IntPtr)(-1) || devInfo == IntPtr.Zero)
        {
            Console.WriteLine("  SetupDiGetClassDevs 失败 err=" + Marshal.GetLastWin32Error());
            return;
        }
        try
        {
            uint idx = 0;
            while (true)
            {
                var ifData = new SpDeviceInterfaceData { cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, idx++, ref ifData)) break;
                uint required = 0;
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0 || required > 4096) continue;
                IntPtr detail = Marshal.AllocHGlobal((int)required);
                Marshal.WriteInt32(detail, 8); // cbSize
                bool ok = SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detail, required, out required, IntPtr.Zero);
                if (!ok) { Marshal.FreeHGlobal(detail); continue; }
                string devPath = Marshal.PtrToStringUni(detail + 4);

                IntPtr h = OpenDevice(devPath, 0);
                if (h == (IntPtr)(-1) || h == IntPtr.Zero) h = OpenDevice(devPath, GENERIC_READ);
                if (h != (IntPtr)(-1) && h != IntPtr.Zero)
                {
                    string serial = "?";
                    var dq = new StoragePropertyQuery { PropertyId = 0, QueryType = 0, AdditionalParameters = new byte[4] };
                    IntPtr inBuf = Marshal.AllocHGlobal(12);
                    Marshal.StructureToPtr(dq, inBuf, false);
                    IntPtr outBuf = Marshal.AllocHGlobal(1024);
                    if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, 12, outBuf, 1024, out uint r, IntPtr.Zero))
                    {
                        var desc = (StorageDeviceDescriptor)Marshal.PtrToStructure(outBuf, typeof(StorageDeviceDescriptor));
                        if (desc.SerialNumberOffset > 0 && desc.SerialNumberOffset < 1024)
                        {
                            byte[] sb = new byte[128];
                            Marshal.Copy(outBuf + (int)desc.SerialNumberOffset, sb, 0, 128);
                            int n = Array.IndexOf(sb, (byte)0);
                            if (n < 0) n = 128;
                            serial = Encoding.ASCII.GetString(sb, 0, n).Trim();
                        }
                    }
                    Marshal.FreeHGlobal(inBuf); Marshal.FreeHGlobal(outBuf);
                    string hv = "";
                    if (TryReadNvmeHealth(h, out string r2)) hv = "OK: " + r2; else hv = "失败: " + r2;
                    Console.WriteLine($"  {devPath}");
                    Console.WriteLine($"    serial={serial} | {hv}");
                    CloseHandle(h);
                }
                Marshal.FreeHGlobal(detail);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(devInfo); }
    }

    static BigInteger ReadU128(byte[] b, int off)
        => new BigInteger(b.AsSpan(off, 16), isUnsigned: true, isBigEndian: false);
}
