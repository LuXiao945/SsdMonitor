using System;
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

    const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr inBuf, uint inBufSize,
        IntPtr outBuf, uint outBufSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr hObject);

    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        foreach (int idx in new[] { 2, 3 })
        {
            string path = "\\\\.\\PhysicalDrive" + idx;
            IntPtr h = CreateFile(path, 0, 3 /*READ|WRITE*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
            if (h == IntPtr.Zero) { Console.WriteLine(path + ": open fail " + Marshal.GetLastWin32Error()); continue; }
            try
            {
                byte[] idCtrl = Query(h, 49 /*StorageAdapterProtocolSpecificProperty*/, 1 /*NVMeDataTypeIdentify*/, 1 /*CNS=Identify Controller*/, 0);
                byte[] idNs = Query(h, 50 /*StorageDeviceProtocolSpecificProperty*/, 1, 0 /*CNS=Identify Namespace*/, 1 /*NSID*/);
                Console.WriteLine("===== " + path + " =====");
                string devSerial = QueryDeviceSerial(h);
                Console.WriteLine("StorageDeviceProperty SerialNumber = [" + (devSerial ?? "读取失败") + "]");
                if (idCtrl != null)
                {
                    Console.WriteLine("Identify Controller:");
                    Console.WriteLine("  SN  = [" + Ascii(idCtrl, 4, 20) + "]");
                    Console.WriteLine("  MN  = [" + Ascii(idCtrl, 24, 40) + "]");
                    Console.WriteLine("  FR  = [" + Ascii(idCtrl, 64, 8) + "]");
                    Console.WriteLine("  raw0..63 = " + BitConverter.ToString(idCtrl, 0, Math.Min(64, idCtrl.Length)));
                }
                else Console.WriteLine("Identify Controller: 读取失败");
                if (idNs != null)
                {
                    Console.WriteLine("Identify Namespace(NSID=1):");
                    Console.WriteLine("  NGUID = " + HexGrouped(idNs, 104, 16));
                    Console.WriteLine("  EUI64 = " + HexGrouped(idNs, 120, 8));
                }
                else Console.WriteLine("Identify Namespace: 读取失败");
            }
            finally { CloseHandle(h); }
        }
    }

    static byte[] Query(IntPtr h, uint propertyId, uint dataType, uint cns, uint nsid)
    {
        const int spdOffset = 8;
        var q = new StoragePropertyQuery { PropertyId = propertyId, QueryType = 0, AdditionalParameters = new byte[4] };
        var p = new StorageProtocolSpecificData
        {
            ProtocolType = 3,                 // NVMe
            DataType = dataType,
            ProtocolDataRequestValue = cns,   // CNS
            ProtocolDataRequestSubValue = nsid,
            ProtocolDataOffset = 40,
            ProtocolDataLength = 4096,
        };
        IntPtr inBuf = Marshal.AllocHGlobal(spdOffset + 40);
        Marshal.StructureToPtr(q, inBuf, false);
        Marshal.StructureToPtr(p, inBuf + spdOffset, false);
        IntPtr outBuf = Marshal.AllocHGlobal(8192);
        for (int i = 0; i < 8192; i++) Marshal.WriteByte(outBuf, i, 0);
        bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, (uint)(spdOffset + 40),
            outBuf, 8192, out uint returned, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(inBuf);
        if (!ok)
        {
            Console.WriteLine($"  IOCTL(DataType={dataType}, CNS={cns}, NSID={nsid}) 失败 err={err}");
            Marshal.FreeHGlobal(outBuf);
            return null;
        }
        byte[] head = new byte[96];
        Marshal.Copy(outBuf, head, 0, 96);
        uint echoedOff = BitConverter.ToUInt32(head, 8 + 16);
        uint echoedLen = BitConverter.ToUInt32(head, 8 + 20);
        int dataOff = 8 + (int)echoedOff;
        Console.WriteLine($"  [debug] echoedOff={echoedOff} echoedLen={echoedLen} returned={returned}");
        if (dataOff < 0 || dataOff + 4096 > 8192)
        {
            Console.WriteLine($"  dataOff={dataOff} 超出缓冲");
            Marshal.FreeHGlobal(outBuf);
            return null;
        }
        byte[] data = new byte[4096];
        Marshal.Copy(outBuf + dataOff, data, 0, 4096);
        Marshal.FreeHGlobal(outBuf);
        return data;
    }

    static string QueryDeviceSerial(IntPtr h)
    {
        // STORAGE_PROPERTY_QUERY: PropertyId=0 (StorageDeviceProperty), QueryType=0 (StandardQuery)
        var q = new StoragePropertyQuery { PropertyId = 0, QueryType = 0, AdditionalParameters = new byte[4] };
        IntPtr inBuf = Marshal.AllocHGlobal(12);
        Marshal.StructureToPtr(q, inBuf, false);
        IntPtr outBuf = Marshal.AllocHGlobal(4096);
        bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, inBuf, 12, outBuf, 4096, out uint returned, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(inBuf);
        if (!ok)
        {
            Console.WriteLine("  StorageDeviceProperty IOCTL 失败 err=" + err);
            Marshal.FreeHGlobal(outBuf);
            return null;
        }
        byte[] buf = new byte[returned];
        Marshal.Copy(outBuf, buf, 0, (int)returned);
        Marshal.FreeHGlobal(outBuf);
        // STORAGE_DEVICE_DESCRIPTOR: SerialNumberOffset 在偏移 24
        int serialOff = BitConverter.ToInt32(buf, 24);
        if (serialOff <= 0 || serialOff >= buf.Length) return "";
        var sb = new StringBuilder();
        for (int i = serialOff; i < buf.Length && buf[i] != 0; i++) sb.Append((char)buf[i]);
        return sb.ToString().Trim();
    }

    static string Ascii(byte[] b, int off, int len)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < len; i++)
        {
            byte c = b[off + i];
            if (c == 0) break;
            sb.Append((char)c);
        }
        return sb.ToString().Trim();
    }

    static string HexGrouped(byte[] b, int off, int len)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < len; i += 2)
        {
            if (i > 0) sb.Append('_');
            sb.Append(b[off + i].ToString("X2"));
            sb.Append(b[off + i + 1].ToString("X2"));
        }
        return sb.ToString();
    }
}
