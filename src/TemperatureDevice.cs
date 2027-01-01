using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace SsdMonitor;

/// <summary>为本次监测创建一个与句柄同寿命的 Windows 软件设备。绝不停止既有服务。</summary>
internal sealed class TemperatureDevice : IDisposable
{
    private static readonly (string Name, string Sha256)[] Package =
    [
        ("PawnIO.inf", "7C1C203E13693531243FBEE3CB87D7B79170EAE89F5729B3F41387FE68A54F0B"),
        ("PawnIO.sys", "FCA6E7D58B0CF38DBB913A2B9E532F48629145D395F454B16A9F58E97B8D3940"),
        ("pawnio.cat", "A37D46840280EFEC92063D3A21014C803939E599B4C0DA4A4D063B79EECA9446"),
        ("DeviceCallback.dll", "910F8F4CB5D94794481A35758F3D2324A6069CD4559D801209B8CE05D64E9919")
    ];

    private readonly Action<string> _log;
    private nint _handle, _native;
    private string _dir;
    private string _instanceId, _ownedInf;
    private DeviceCreated _callback;
    internal bool Created => _handle != 0;
    internal bool Cleaned { get; private set; } = true;

    internal static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool AlreadyInstalled()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        return service != null;
    }

    internal static bool PendingRemoval()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        return service?.GetValue("DeleteFlag") is 1;
    }

    // Windows 可能保留已卸载包的待删除项。只允许即插即用管理器重新枚举同一版本，
    // 不写注册表、不修改其他软件的服务、也不强制替换正在使用的驱动包。
    private static bool PreviousPackageRemoved()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        const string image = @"\SystemRoot\System32\DriverStore\FileRepository\pawnio.inf_amd64_a72a2f969b8b7496\PawnIO.sys";
        return key?.GetValue("DeleteFlag") is 1 && key.GetValue("Start") is 4 &&
            string.Equals(key.GetValue("ImagePath") as string, image, StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository\pawnio.inf_amd64_a72a2f969b8b7496\PawnIO.sys"));
    }

    private TemperatureDevice(Action<string> log) => _log = log;

    internal static TemperatureDevice Start(Action<string> log)
    {
        var session = new TemperatureDevice(log);
        try
        {
            if (!IntelPackageSensor.Supported || RuntimeInformation.OSArchitecture != Architecture.X64 ||
                !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return session;
            if (!IsAdmin()) { log("当前权限无法加载 CPU 温度驱动"); return session; }
            if (AlreadyInstalled() && !PreviousPackageRemoved())
            {
                log("已检测到 PawnIO，保留原有驱动状态");
                return session;
            }
            session.StagePackage();
            session.Connect();
            log("已加载本次监测的 CPU 温度驱动");
        }
        catch (Exception e)
        {
            log($"CPU 温度驱动加载失败（{e.Message}）");
            session.Dispose();
        }
        return session;
    }

    private static byte[] ReadResource(string name, string expected)
    {
        using var stream = typeof(TemperatureDevice).Assembly.GetManifestResourceStream("SsdMonitor.Driver." + name)
            ?? throw new InvalidDataException("缺少内嵌资源 " + name);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException(name + " 校验失败");
        return bytes;
    }

    internal static void VerifyPackage()
    {
        foreach (var (name, hash) in Package) ReadResource(name, hash);
    }

    private void StagePackage()
    {
        // 在标准用户不可写的路径下临时展开，Windows 还会验证微软签名的 CAT。
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SsdMonitor-Stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dir = dir;
        try
        {
            foreach (var (name, hash) in Package)
            {
                var bytes = ReadResource(name, hash);
                using var file = new FileStream(Path.Combine(dir, name), FileMode.CreateNew, FileAccess.Write);
                file.Write(bytes);
            }
            const int spostPath = 1, noOverwrite = 8;
            var dest = new StringBuilder(512);
            if (SetupCopyOEMInfW(Path.Combine(dir, "PawnIO.inf"), dir, spostPath, noOverwrite,
                dest, dest.Capacity, out _, 0))
            {
                _ownedInf = Path.GetFileName(dest.ToString());
                _log("已暂存签名驱动包 " + _ownedInf);
            }
            else
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != 80) throw new Win32Exception(error); // ERROR_FILE_EXISTS
                _log("复用已有的驱动包，退出时保留该包");
            }
        }
        finally
        {
            foreach (var (name, _) in Package)
                if (name != "DeviceCallback.dll") File.Delete(Path.Combine(dir, name));
        }
    }

    private void Connect()
    {
        var info = new CreateInfo
        {
            Size = Marshal.SizeOf<CreateInfo>(), Instance = "IntelPackage",
            HardwareIds = "Root\\PawnIO\0", Description = "SSD 硬盘监测 · Intel CPU 温度",
            Capabilities = 1 | 8, // Removable | DriverRequired
        };
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _callback = (result, id) =>
        {
            if (result >= 0) _instanceId = id;
            ready.TrySetResult(result);
        };
        _native = NativeLibrary.Load(Path.Combine(_dir, "DeviceCallback.dll"));
        var entry = NativeLibrary.GetExport(_native, "DeviceCreated");
        int hr = SwDeviceCreate("SsdMonitorTemp", @"HTREE\ROOT\0", ref info, 0, 0, entry,
            Marshal.GetFunctionPointerForDelegate(_callback), out var h);
        if (hr < 0) throw new InvalidOperationException($"创建设备失败 0x{hr:X8}");
        _handle = h;
        if (!ready.Task.Wait(12000)) throw new TimeoutException("创建设备超时");
        Marshal.ThrowExceptionForHR(ready.Task.Result);
        if (string.IsNullOrEmpty(_instanceId)) throw new InvalidDataException("缺少设备实例标识");

        var timer = Stopwatch.StartNew();
        uint problem = 0;
        do
        {
            if (CM_Locate_DevNodeW(out uint node, _instanceId, 0) == 0 &&
                CM_Get_DevNode_Status(out uint flags, out problem, node, 0) == 0 &&
                (flags & 8) != 0) return; // DN_STARTED
            Thread.Sleep(100);
        } while (timer.ElapsedMilliseconds < 10000);
        throw new TimeoutException($"设备未启动，PnP 问题码 {problem}");
    }

    public void Dispose()
    {
        if (_handle == 0 && _ownedInf == null && _dir == null) return;
        try
        {
            if (_handle != 0)
            {
                SwDeviceClose(_handle);
                GC.KeepAlive(_callback);
                _handle = 0;
                // SwDeviceClose 只发起拔出，等设备消失后再移除本次创建的非在场节点。
                if (_instanceId != null)
                {
                    var timer = Stopwatch.StartNew();
                    while (CM_Locate_DevNodeW(out _, _instanceId, 0) == 0 && timer.ElapsedMilliseconds < 5000)
                        Thread.Sleep(50);
                    if (CM_Locate_DevNodeW(out _, _instanceId, 0) == 0)
                        throw new TimeoutException("正在等待 Windows 释放测温设备");
                    if (CM_Locate_DevNodeW(out uint node, _instanceId, 1) == 0)
                    {
                        uint cr = CM_Uninstall_DevNode(node, 0);
                        if (cr != 0 && cr != 13) throw new InvalidOperationException($"移除测温设备返回 {cr}");
                    }
                    _log("已释放本次测温设备");
                }
            }
            if (_ownedInf != null)
            {
                // 禁用强制卸载。若其他设备已开始使用相同驱动包，由系统保留。
                if (!SetupUninstallOEMInfW(_ownedInf, 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                _log("已移除本次暂存的驱动包 " + _ownedInf);
                _ownedInf = null;
            }
        }
        catch (Exception ex)
        {
            Cleaned = false;
            _log($"Windows 未完成 CPU 温度驱动清理（{ex.Message}）");
        }
        finally
        {
            if (_native != 0 && _handle == 0)
            {
                NativeLibrary.Free(_native);
                _native = 0;
            }
            if (_dir != null && _native == 0)
            {
                try
                {
                    File.Delete(Path.Combine(_dir, "DeviceCallback.dll"));
                    Directory.Delete(_dir);
                    _dir = null;
                }
                catch (Exception e) { Cleaned = false; _log("临时文件清理失败 " + e.Message); }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CreateInfo
    {
        internal int Size;
        internal string Instance, HardwareIds;
        internal nint CompatibleIds, Container;
        internal int Capabilities;
        internal string Description;
        internal nint Location, Security;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate void DeviceCreated(int hr, string instance);

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupCopyOEMInfW(string inf, string dir, int media, int style,
        StringBuilder dest, int size, out int required, nint component);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupUninstallOEMInfW(string inf, int flags, nint reserved);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SwDeviceCreate(string name, string parent, ref CreateInfo info, int count,
        nint props, nint callback, nint ctx, out nint device);
    [DllImport("cfgmgr32.dll")]
    private static extern void SwDeviceClose(nint device);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, int flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint flags, out uint problem, uint node, int options);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Uninstall_DevNode(uint node, int flags);
}
