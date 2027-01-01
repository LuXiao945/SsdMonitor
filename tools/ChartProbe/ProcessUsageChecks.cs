using System.Diagnostics;
using SsdMonitor;
using static SsdMonitor.ProcessUsageSampler;

internal static class ProcessUsageChecks
{
    public static void Run(string dataPath, bool live)
    {
        CheckIntelSensor();
        Check(CpuTemperatureReader.Decode(@"ACPI\ThermalZone\CPU0_0", 3170) == 43.9
            && CpuTemperatureReader.Decode(@"\_TZ.TCPU", 3200) == 46.9
            && CpuTemperatureReader.Decode(@"ACPI\ThermalZone\TZ00_0", 3010) == null
            && CpuTemperatureReader.Decode("GPU0", 3200) == null
            && CpuTemperatureReader.Decode("CPU0", 0) == null, "处理器热区筛选或单位转换错误");
        var before = new Dictionary<int, Counters>
        {
            [1] = new("模拟计算.exe", 10, 30, 200),
            [2] = new("模拟绘制.exe", 20, 900, 9000),
            [3] = new("模拟传输.exe", 30, 50, 100),
        };
        var after = new Dictionary<int, Counters>
        {
            [1] = new("模拟计算.exe", 10, 60, 201),
            [2] = new("模拟绘制.exe", 20, 904, 9005),
            [3] = new("模拟传输.exe", 30, 55, 200),
        };
        var gpu = new Dictionary<int, double> { [1] = 10, [2] = 80, [3] = 1 };
        var leaders = Rank(before, after, gpu, 100);
        Check(leaders == new ProcessLeaders("模拟计算.exe", "模拟绘制.exe", "模拟传输.exe"),
            "应按本次增量和引擎占用分别排名");

        // 旧 PID 的 GPU 数据不能归给新进程，新进程的 CPU 和磁盘计数从零开始。
        after[2] = new("模拟重启.exe", 101, 40, 120);
        Check(Rank(before, after, gpu, 100) == new ProcessLeaders("模拟重启.exe", "模拟计算.exe", "模拟重启.exe"),
            "PID 复用时进程归属错误");
        var idle = Rank(before, before, new() { [1] = 0 }, 100);
        Check(idle == new ProcessLeaders("", "", ""), "空闲时不应选取任意进程");
        var cpuOnly = new Dictionary<int, Counters> { [1] = new("模拟计算.exe", 10, 60, null) };
        var partial = Rank(before, cpuOnly, null, 100);
        Check(partial == new ProcessLeaders("模拟计算.exe", null, null), "缺失的计数器应与空闲区分");
        Check(Rank(new(), new(), null, 100) == new ProcessLeaders(null, null, null), "空快照应标记为不可用");

        // 独立的虚构硬盘，只写入上述模拟数据。第一条不带 Leaders，验证旧记录兼容性。
        var settings = new AppSettings { DataPath = dataPath };
        var sample = new SmartSample { Time = DateTime.Today.AddHours(9), TempC = 35 };
        string serial = "FAKE_USAGE_" + Guid.NewGuid().ToString("N");
        string file = DailyExporter.RecordFile(dataPath, sample.Time, serial);
        try
        {
            ProcessLeaders[] expected = [null, leaders, idle, partial];
            (double? CpuC, double? GpuC)[] temperatures = [default, (51.5, 42.8), (43, null), (null, 39.4)];
            for (int i = 0; i < expected.Length; i++)
            {
                Recorder.SaveRecordFor(sample, serial, settings, expected[i], temperatures[i]);
                sample.Time = sample.Time.AddSeconds(settings.IntervalSeconds);
            }
            var records = DailyExporter.LoadRecords(file);
            Check(records.Select(r => r.Leaders).SequenceEqual(expected) && records.All(r => r.TempC == 35),
                "JSONL 回读丢失进程信息或 SMART 数据");
            Check(records.Select(r => (r.CpuTempC, r.GpuTempC)).SequenceEqual(temperatures),
                "JSONL 回读丢失温度或缺失标记");
        }
        finally { if (File.Exists(file)) File.Delete(file); }

        if (!live) return;
        using (var zones = PdhQuery.Start(CpuTemperatureReader.CounterPath))
        {
            int count = 0;
            zones?.Read((name, value) =>
            {
                count++;
                Console.WriteLine($"Windows 热区 {name}  原始值 {value}");
            });
            Console.WriteLine($"热区计数器共 {count} 项");
        }
        long begin = Stopwatch.GetTimestamp();
        var sensor = HardwareTemperatureReader.Read();
        Console.WriteLine($"Intel 封装测温能力 {IntelPackageSensor.Supported}，CPU 采样状态 {CpuTemperatureReader.Status}");
        double elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        static string Temperature(double? c) => c.HasValue ? $"{c:0.#} °C" : "不可用";
        Console.WriteLine($"温度采样  CPU {Temperature(sensor.CpuC)}  GPU {Temperature(sensor.GpuC)}  耗时 {elapsed:0.0} ms");
        var result = CaptureAsync().GetAwaiter().GetResult();
        static string Status(string name) => name switch { null => "不可用", "" => "空闲", _ => "已采集" };
        Console.WriteLine($"实时采样  CPU {Status(result.Cpu)}  GPU {Status(result.Gpu)}  磁盘 {Status(result.Disk)}");

        // 在测试目录写入独立的临时文件，对照当前测试进程的磁盘计数，不打印或保存真实进程名。
        if (Snapshot().GetValueOrDefault(Environment.ProcessId).DiskBytes is ulong start)
        {
            string probe = Path.Combine(dataPath, Path.GetRandomFileName());
            using var output = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough | FileOptions.DeleteOnClose);
            output.Write(new byte[512 * 1024]);
            output.Flush(true);
            ulong? end = Snapshot().GetValueOrDefault(Environment.ProcessId).DiskBytes;
            Console.WriteLine($"进程磁盘计数增量 {end - start:N0} 字节");
            Check(end > start, "测试写入没有反映在进程磁盘计数中");
        }
    }

    private static void CheckIntelSensor()
    {
        // 模拟整个设备通信过程，验证使用的签名模块、读操作、字节布局和错误处理。
        double? Simulate(ulong target, ulong thermal, int failAt = -1, bool shortReply = false)
        {
            int step = 0;
            bool Transfer(uint code, byte[] input, byte[] output, out int written)
            {
                written = 0;
                int current = step++;
                if (current == 0)
                {
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
                    Check(code == 0xA1B22084 && output == null &&
                        hash == "30A5A302283DE1E080DFEE99E686ECA91D7E53E911095CB91A320FB961F1CE12",
                        "IntelMSR 资源或模块加载请求不正确");
                    return failAt != current;
                }
                Check(current <= 2 && code == 0xA1B22104 && input.Length == 40 && output.Length == 8 &&
                    System.Text.Encoding.ASCII.GetString(input, 0, 32).TrimEnd('\0') == "ioctl_read_msr" &&
                    BitConverter.ToUInt64(input, 32) == (current == 1 ? 0x1A2UL : 0x1B1UL),
                    "只应读取目标温度和封装热状态");
                BitConverter.TryWriteBytes(output, current == 1 ? target : thermal);
                written = current == 2 && shortReply ? 4 : 8;
                return current != failAt;
            }
            var value = IntelPackageSensor.Sample(Transfer).Celsius;
            Check(step == (failAt < 0 ? 3 : failAt + 1), "应在设备报错时停止读取");
            return value;
        }

        const ulong tj = 100UL << 16, good = 0x80000000 | (57UL << 16);
        Check(Simulate(tj, good) == 43 && Simulate(0x055F0000, good) == 38 &&
            Simulate(tj, 0x80000000) == 100, "Intel 温度换算错误");
        Check(Simulate(0, good) == null && Simulate(tj, 57UL << 16) == null &&
            Simulate(tj, 0x807F0000) == null && Simulate(tj, good, shortReply: true) == null,
            "不应接受无效读数、越界读数或不完整响应");
        for (int step = 0; step <= 2; step++)
            Check(Simulate(tj, good, step) == null, "驱动请求失败时应留空");
        Console.WriteLine("Intel 封装温度模拟通信、模块校验和异常分支通过。");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
