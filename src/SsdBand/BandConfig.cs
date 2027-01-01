using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SsdMonitor;

namespace SsdBand;

/// <summary>band 调试日志(写入 band 目录 band_trace.log，便于排查 explorer 内加载问题)</summary>
public static class BandTrace
{
    public static void Log(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SsdBand");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "band_trace.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\r\n");
        }
        catch { }
    }
}

/// <summary>任务栏组件只注册一次，主程序可能从另一份便携目录启动。</summary>
public static class BandConfig
{
    private static string _configDir;

    public static string ConfigDir
    {
        get
        {
            if (_configDir == null)
            {
                try
                {
                    string dll = typeof(BandConfig).Assembly.Location; // ...\band\SsdBand.dll
                    if (string.IsNullOrEmpty(dll))
                        dll = Path.Combine(AppContext.BaseDirectory ?? "", "SsdBand.dll");
                    string bandDir = Path.GetDirectoryName(dll);       // ...\band
                    _configDir = Path.GetDirectoryName(bandDir);       // 硬盘监测软件
                    if (string.IsNullOrEmpty(_configDir)) _configDir = AppContext.BaseDirectory;
                }
                catch { _configDir = AppContext.BaseDirectory; }
            }
            return _configDir;
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    // 仅在后台轮询时查询。不要让 Explorer 窗口线程等待进程枚举。
    public static string ResolveConfigPath()
    {
        try
        {
            using var host = Process.GetCurrentProcess();
            var monitors = Process.GetProcessesByName("SsdMonitor");
            try
            {
                // 单实例程序重复启动时，保留原先运行的实例。
                string path = null;
                DateTime earliest = DateTime.MaxValue;
                foreach (var monitor in monitors)
                {
                    try
                    {
                        if (monitor.SessionId != host.SessionId) continue;
                        var started = monitor.StartTime;
                        if (started >= earliest) continue;
                        string exe = monitor.MainModule?.FileName;
                        if (string.IsNullOrEmpty(exe)) continue;
                        string config = Path.Combine(Path.GetDirectoryName(exe), "config.json");
                        if (!File.Exists(config)) continue;
                        path = config;
                        earliest = started;
                    }
                    catch (InvalidOperationException) { } // 刚退出
                    catch (System.ComponentModel.Win32Exception) { } // 无法读取进程路径
                }
                return path ?? ConfigPath;
            }
            finally { foreach (var monitor in monitors) monitor.Dispose(); }
        }
        catch { return ConfigPath; }
    }

    public static List<string> ReadTaskbarSerials(string configPath = null)
    {
        try
        {
            configPath ??= ConfigPath;
            if (!File.Exists(configPath)) return new List<string>();
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(configPath));
            return s?.TaskbarSerials ?? new List<string>();
        }
        catch { return new List<string>(); }
    }
}
