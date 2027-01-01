using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SsdMonitor;

// 同一 EXE 的测温进程独占设备句柄。主窗口退出或意外中断时管道关闭，进程随即清理设备。
// 管道只接受固定的测温和进程读写统计命令，数据库和报表在主进程写入。
internal sealed class TemperatureHost : IDisposable
{
    internal const string Mode = "--ssd-cpu-session";
    private const byte Sample = 1, BeginTrace = 2, FlushTrace = 3, EndTrace = 4;
    private readonly object _gate = new();
    private NamedPipeServerStream _pipe;
    private Process _child;
    private string _error;
    private bool _closed;

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    internal void Start(bool traceOnly = false)
    {
        lock (_gate) StartLocked(traceOnly);
    }

    private void StartLocked(bool traceOnly)
    {
        if (_pipe != null || _closed || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        if (!traceOnly && !IntelPackageSensor.Supported && App.Settings?.TrackIo != true) return;
        try
        {
            string token = Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream("SsdMonitor.Temp." + token, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            bool elevate = !TemperatureDevice.IsAdmin();
            var options = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = elevate, Arguments = $"{Mode} {token}" + (traceOnly ? " --trace-only" : ""),
                WorkingDirectory = Environment.SystemDirectory
            };
            if (elevate) options.Verb = "runas";
            _child = Process.Start(options);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            _pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out int pid) || pid != _child.Id)
                throw new IOException("测温进程身份不匹配");
        }
        catch (Exception e)
        {
            _error = e is Win32Exception { NativeErrorCode: 1223 } ? "已取消监测辅助进程授权"
                : "无法启动监测辅助进程 · " + e.Message;
            _pipe?.Dispose();
            _pipe = null;
            AppLog.Post(_error);
        }
    }

    internal (double? Celsius, string Status) Read()
    {
        lock (_gate)
        {
            if (_closed) return (null, "测温已结束");
            if (_pipe == null) return _error == null ? IntelPackageSensor.Read() : (null, _error);
            try
            {
                _pipe.WriteByte(Sample);
                var data = new byte[1];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                _pipe.ReadExactlyAsync(data, timeout.Token).AsTask().GetAwaiter().GetResult();
                return data[0] switch
                {
                    >= 1 and <= 125 => (data[0], IntelPackageSensor.Source),
                    250 => (null, "Windows 正在释放上一次的测温服务，将在下次采样重试"),
                    251 => (null, "无法加载内嵌的 CPU 测温驱动"),
                    _ => (null, "Intel CPU 封装温度不可用")
                };
            }
            catch (Exception)
            {
                _pipe.Dispose();
                _pipe = null;
                _error = "CPU 测温进程没有响应";
                return (null, _error);
            }
        }
    }

    internal IoBatch Trace(bool start = false, bool stop = false)
    {
        lock (_gate)
        {
            if (_pipe == null) return new([], 0, _error ?? "需要管理员权限才能启用进程读写分析");
            try
            {
                _pipe.WriteByte(start ? BeginTrace : stop ? EndTrace : FlushTrace);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                byte[] header = new byte[4];
                _pipe.ReadExactlyAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult();
                int size = BitConverter.ToInt32(header);
                if (size is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("进程统计数据长度异常");
                var payload = new byte[size];
                _pipe.ReadExactlyAsync(payload, timeout.Token).AsTask().GetAwaiter().GetResult();
                return JsonSerializer.Deserialize<IoBatch>(payload) ?? throw new InvalidDataException("进程统计数据为空");
            }
            catch (Exception ex)
            {
                // 统计和测温共用管道。读取中断后丢弃连接，避免把统计数据误读为温度。
                _pipe.Dispose();
                _pipe = null;
                _error = "监测辅助进程通信失败 · " + ex.Message;
                return new([], 0, _error);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _pipe?.Dispose();
            if (_child == null) return;
            using (_child)
            {
                if (!_child.WaitForExit(7000) || _child.ExitCode != 0)
                    AppLog.Post("测温进程未正常结束，请检查 Windows 设备状态");
            }
        }
    }

    internal static int Run(string[] args)
    {
        bool traceOnly = args.Length == 3 && args[2] == "--trace-only";
        if ((!traceOnly && args.Length != 2) || !Guid.TryParseExact(args[1], "N", out _) || !TemperatureDevice.IsAdmin()) return 1;
        TemperatureDevice device = null;
        IoTrace trace = null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", "SsdMonitor.Temp." + args[1], PipeDirection.InOut,
                PipeOptions.None, TokenImpersonationLevel.Identification);
            pipe.Connect(5000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid)) return 1;
            using var parent = Process.GetProcessById(pid);
            if (!string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return 1;
            if (!traceOnly && IntelPackageSensor.Supported)
            {
                try { device = TemperatureDevice.Start(AppLog.Post); }
                catch (Exception ex) { AppLog.Post("CPU 测温启动失败 · " + ex.Message); }
            }
            bool pending = device != null && !device.Created && TemperatureDevice.PendingRemoval();
            while (true)
            {
                int command = pipe.ReadByte();
                if (command is BeginTrace or FlushTrace or EndTrace)
                {
                    IoBatch batch;
                    try
                    {
                        if (command == BeginTrace) trace ??= new IoTrace();
                        batch = command == BeginTrace ? new([], 0) : trace?.Drain(command == EndTrace) ?? new([], 0, "追踪未启动");
                        if (command == EndTrace || batch.Error != null)
                        {
                            trace?.Dispose();
                            trace = null;
                        }
                    }
                    catch (Exception ex) { batch = new([], 0, "进程追踪不可用 · " + ex.Message); }
                    byte[] data = JsonSerializer.SerializeToUtf8Bytes(batch);
                    pipe.Write(BitConverter.GetBytes(data.Length));
                    pipe.Write(data);
                    continue;
                }
                if (command != Sample) break;
                if (device == null) { pipe.WriteByte(251); continue; }
                if (pending)
                {
                    if (TemperatureDevice.PendingRemoval()) { pipe.WriteByte(250); continue; }
                    device.Dispose();
                    device = TemperatureDevice.Start(AppLog.Post);
                    pending = false;
                }
                var (value, _) = IntelPackageSensor.Read();
                pipe.WriteByte(value.HasValue ? (byte)value.Value : device.Created ? (byte)252 : (byte)251);
            }
        }
        catch (IOException) { /* 主进程关闭管道。 */ }
        catch (Exception) { return 1; }
        finally { try { trace?.Dispose(); } finally { device?.Dispose(); } }
        return device?.Cleaned == false ? 2 : 0;
    }
}
