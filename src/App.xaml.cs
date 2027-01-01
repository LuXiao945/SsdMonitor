using System.IO;
using System.Windows;

namespace SsdMonitor;

public partial class App : System.Windows.Application
{
    private static Mutex _mutex;
    private static bool _normalInstance;
    public static AppSettings Settings { get; set; }
    public static List<DiskInfo> Disks { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.FirstOrDefault() == TemperatureHost.Mode)
        {
            Shutdown(TemperatureHost.Run(e.Args));
            return;
        }
        // 命令行注册模式：注册/卸载任务栏工具栏(DeskBand)组件后立即退出
        if (e.Args.Contains("--register-band"))
        {
            int code = BandRegistrar.Register();
            Shutdown(code);
            return;
        }
        if (e.Args.Contains("--unregister-band"))
        {
            int code = BandRegistrar.Unregister();
            Shutdown(code);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.ExceptionObject}\r\n");
            }
            catch { }
        };

        base.OnStartup(e);

        _mutex = new Mutex(true, "SsdMonitor_SingleInstance_2026", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("SSD 硬盘监测已经在运行中。\n如需打开窗口，请查看系统托盘图标。", "SSD 硬盘监测",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _normalInstance = true;

        DispatcherUnhandledException += (s, args) =>
        {
            AppLog.Post("未处理异常: " + args.Exception.Message);
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Dispatcher: {args.Exception}\r\n");
            }
            catch { }
            args.Handled = true;
        };

        Settings = SettingsService.Load();
        Disks = DiskEnumerator.Enumerate();

        // 旧版序列号(NVMe 的 NGUID/EUI-64) → 真实序列号(Identify Controller SN) 的数据迁移
        try { SerialMigrator.Migrate(Settings, Disks); } catch { }

        // 首次运行: 默认选中全部 SSD
        if (Settings.SelectedSerials.Count == 0)
        {
            Settings.SelectedSerials = Disks.Where(d => d.IsSsd).Select(d => d.Serial).ToList();
            SettingsService.Save(Settings);
            AppLog.Post("首次运行，已默认选中全部 SSD 硬盘，可在“设置”中调整");
        }

        AutoStartHelper.Apply(Settings.AutoStart);

        var win = new MainWindow();
        MainWindow = win;
        CpuTemperatureReader.Host.Start();
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 兜底：正常实例退出时也要取消任务栏工具栏勾选（CLI 注册/卸载助手进程不动工具栏）
        if (_normalInstance)
        {
            CpuTemperatureReader.Host.Dispose();
            try
            {
                if (Environment.OSVersion.Version.Build < 22000 && BandRegistrar.IsRegistered())
                    TrayDeskBand.Sync(false);
            }
            catch { }
        }
        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
        }
        base.OnExit(e);
    }
}
