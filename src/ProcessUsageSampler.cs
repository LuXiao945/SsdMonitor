using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SsdMonitor;

/// <summary>在一次 SMART 记录前用约一秒的计数器差值排名，只将进程名写入历史。</summary>
internal static class ProcessUsageSampler
{
    internal readonly record struct Counters(string Name, long Created, long CpuTime, ulong? DiskBytes);

    public static async Task<ProcessLeaders> CaptureAsync()
    {
        try
        {
            using var gpu = PdhQuery.Start(@"\GPU Engine(*)\Utilization Percentage");
            var started = DateTime.UtcNow.ToFileTimeUtc();
            var before = Snapshot();
            await Task.Delay(1000).ConfigureAwait(false);
            var after = Snapshot();
            return Rank(before, after, gpu?.ReadGpuEngines(), started);
        }
        catch (Exception ex)
        {
            // 即使系统不提供性能数据，也照常保存 SMART 记录。
            AppLog.Post("无法读取进程占用: " + ex.Message);
            return new(null, null, null);
        }
    }

    internal static ProcessLeaders Rank(Dictionary<int, Counters> before, Dictionary<int, Counters> after,
        Dictionary<int, double> gpu, long started)
    {
        string cpuName = null, diskName = null, gpuName = null;
        long bestCpu = 0;
        ulong bestDisk = 0;
        double bestGpu = 0;
        foreach (var (pid, current) in after)
        {
            if (pid == 0 || string.IsNullOrEmpty(current.Name)) continue;
            bool same = before.TryGetValue(pid, out var previous) && previous.Created == current.Created;
            // 刚启动的进程从零计数。PID 被复用时不能减去原进程的累计值。
            if (!same)
            {
                if (current.Created < started) continue;
                previous = new Counters(current.Name, current.Created, 0, 0);
            }

            if (current.CpuTime >= previous.CpuTime)
            {
                cpuName ??= "";
                long cpu = current.CpuTime - previous.CpuTime;
                if (cpu > bestCpu) (bestCpu, cpuName) = (cpu, current.Name);
            }
            if (current.DiskBytes is ulong end && previous.DiskBytes is ulong start && end >= start)
            {
                diskName ??= "";
                if (end - start > bestDisk) (bestDisk, diskName) = (end - start, current.Name);
            }
            if (gpu != null && gpu.TryGetValue(pid, out double usage) && (same || !before.ContainsKey(pid)))
            {
                gpuName ??= "";
                if (usage > bestGpu) (bestGpu, gpuName) = (usage, current.Name);
            }
        }
        return new(cpuName, gpuName, diskName);
    }

    // 64 位 Windows 的 SYSTEM_PROCESS_INFORMATION 及紧随其后的线程数组。
    // 使用扩展结构中的 PROCESS_DISK_COUNTERS，避免把网络和管道 I/O 当成磁盘读写。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct ProcessInfo
    {
        [FieldOffset(0)] public uint Next;
        [FieldOffset(4)] public uint Threads;
        [FieldOffset(32)] public long Created;
        [FieldOffset(40)] public long UserTime;
        [FieldOffset(48)] public long KernelTime;
        [FieldOffset(56)] public ushort NameBytes;
        [FieldOffset(64)] public nint Name;
        [FieldOffset(80)] public nint Pid;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, nint buffer, int size, out int used);

    internal static Dictionary<int, Counters> Snapshot()
    {
        if (Environment.Is64BitProcess)
        {
            const int systemProcessInformation = 5;
            const int lengthMismatch = unchecked((int)0xC0000004);
            for (int size = 1024 * 1024; size <= 64 * 1024 * 1024;)
            {
                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int status = NtQuerySystemInformation(systemProcessInformation, buffer, size, out int used);
                    if (status == lengthMismatch)
                    {
                        size = Math.Max(size * 2, used);
                        continue;
                    }
                    if (status == 0 && used > 0 && used <= size)
                    {
                        var result = ParseProcesses(buffer, used);
                        if (result.Count > 0) return result;
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        // 无法使用扩展计数器时，保留 CPU 和可读的 GPU 数据。
        var fallback = new Dictionary<int, Counters>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == 0) continue;
                    fallback[process.Id] = new(process.ProcessName, process.StartTime.ToFileTimeUtc(),
                        process.TotalProcessorTime.Ticks, null);
                }
                catch (InvalidOperationException) { } // 已退出
                catch (System.ComponentModel.Win32Exception) { } // 无权访问
            }
        }
        return fallback;
    }

    private static Dictionary<int, Counters> ParseProcesses(nint buffer, int size)
    {
        var result = new Dictionary<int, Counters>();
        int headerSize = Marshal.SizeOf<ProcessInfo>();
        const int threadSize = 80;
        for (int offset = 0; offset <= size - headerSize;)
        {
            nint entry = buffer + offset;
            var info = Marshal.PtrToStructure<ProcessInfo>(entry);
            int remaining = size - offset;
            if (info.Next > remaining || (info.Next != 0 && info.Next < headerSize)) break;
            int length = info.Next == 0 ? remaining : (int)info.Next;
            long nameOffset = info.Name - entry;
            if (info.Pid > 0 && info.NameBytes > 0 && nameOffset >= headerSize && nameOffset <= length - info.NameBytes)
            {
                var name = Marshal.PtrToStringUni(info.Name, info.NameBytes / 2);
                long extension = headerSize + (long)info.Threads * threadSize;
                ulong? disk = null;
                // 部分系统没有扩展结构。仅在进程名之前能容纳完整磁盘计数器时解析。
                if (OperatingSystem.IsWindowsVersionAtLeast(10) && extension + 40 <= nameOffset)
                {
                    ulong read = (ulong)Marshal.ReadInt64(entry, (int)extension);
                    ulong written = (ulong)Marshal.ReadInt64(entry, (int)extension + 8);
                    disk = read + written;
                }
                result[(int)info.Pid] = new(name, info.Created, info.KernelTime + info.UserTime, disk);
            }
            if (info.Next == 0) break;
            offset += length;
        }
        return result;
    }
}
