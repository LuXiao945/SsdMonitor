using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ClosedXML.Excel;
using SsdMonitor;

internal static class IoChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(Action<Window, string, int, int> render)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "fakedata", "io-" + Guid.NewGuid().ToString("N"));
        var old = App.Settings;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var settings = App.Settings = new AppSettings { DataPath = root };
        var ssd = new DiskInfo { DriveIndex = 0, Model = "NVMe SSD 2 TB", Serial = "FAKE0", MediaType = 4 };
        var hdd = new DiskInfo { DriveIndex = 1, Model = "SATA HDD 1 TB", Serial = "FAKE1", MediaType = 3 };
        List<DiskInfo> disks = [ssd,hdd];
        var today = DateTime.Today;
        var end = today.AddDays(1);
        var now = today.AddHours(9);
        IoItem Item(int disk, string process, long w, DateTime time, IoLayer layer = IoLayer.File, long read = 0) =>
            new(new(IoStore.Minute(time), disk, layer, process), new IoAmount { Write = w, Read = read, Writes = w > 0 ? 9 : 0, Reads = read > 0 ? 2 : 0 });
        void Save(params IoItem[] items) => IoStore.Save(settings, disks, new(items.ToList(), 0), now);
        try
        {
            Save(Item(1,"Test.exe",29_000_000,now), Item(0,"Test.exe",22_000_000,now),
                 Item(1,"Test.exe",21_000_000,now,IoLayer.Disk), Item(0,"reader.exe",0,now,IoLayer.File,120_000_000));
            Check(!IoStore.Query(settings,today,end).Any(), "不同硬盘或两层数据错误叠加");
            Save(Item(1,"test.exe",21_000_000,now.AddMinutes(1)));
            var passed = IoStore.Query(settings,today,end).Single();
            Check(passed.Disk == hdd.Serial && passed.Write == 50_000_000 && passed.Writes == 18, "50 MB 临界值或机械盘累计错误");
            Check(IoStore.Query(settings,today,end,IoLayer.File,hdd.Serial, "TEST.EXE",true).Count == 2, "未回计门槛前明细");
            settings.MinDailyWriteMb = 0;
            Check(IoStore.Query(settings,today,end).Count == 4, "读取进程未显示");
            settings.MinDailyWriteMb = 50;
            Save(Item(1,"old.exe",70_000_000,now.AddDays(-91)),Item(1,"small.exe",49999999,now.AddDays(-1)));
            IoStore.Maintain(settings, now);
            Check(IoStore.Query(settings,today.AddDays(-100),today).Count == 1 &&
                IoStore.Query(settings,today.AddDays(-100),today,minutes:true).Count == 0,"90 天过期清理或每日汇总错误");
            IoStore.Save(settings, disks, new([], 11), now.AddDays(-2));
            Check(IoStore.Lost(settings,today.AddDays(-2),today) == 11, "丢失事件统计错误");
            List<IoItem> data = new();
            string[] names = ["Studio.exe","Backup.exe","Browser.exe","System","Photo.exe","Editor.exe","Search.exe",
                "Media.exe","Sync.exe","Store.exe","Download.exe","Launcher.exe"];
            for (int i = 0; i < names.Length; i++)
            for (int t = 0; t < 60; t++)
            {
                long w = (long)((1 + Math.Sin(t * 0.22) * .43 + t % 7 * .17) * 50000000 / (1 + i * 2));
                data.Add(Item(1,names[i],w,now.AddMinutes(t),IoLayer.File,w / 2 + (t % 4) * 1700000));
                data.Add(Item(0,names[i],w / 2,now.AddMinutes(t),IoLayer.File,w));
                data.Add(Item(0,names[i],w / 4,now.AddMinutes(t),IoLayer.Disk,w / 3));
                data.Add(Item(1,names[i],w / 3,now.AddMinutes(t),IoLayer.Disk,w / 4));
            }
            Save(data.ToArray());
            IoStore.ExportDue(settings,now,true);
            string file = Path.Combine(root, $"进程读写_{today:yyyy-MM-dd}.xlsx");
            using (var wb = new XLWorkbook(file))
                Check(wb.Worksheets.Count == 2 && wb.Worksheet("物理磁盘").LastRowUsed().RowNumber() > 2 &&
                    wb.Worksheet("文件请求").Column(3).CellsUsed().Any(c => c.GetString() == "FAKE1") &&
                    wb.Worksheet("文件请求").Column(3).CellsUsed().Any(c => c.GetString() == "FAKE0"),"日报内容错误");
            var win = new IoWindow(hdd,disks);
            var grid = (DataGrid)win.FindName("GridRows");
            void Wait()
            {
                for (int i=0; i<40; i++)
                {
                    Thread.Sleep(15);
                    win.Dispatcher.Invoke(() => {}, DispatcherPriority.ApplicationIdle);
                }
            }
            Wait();
            Check(grid.Items.Count >= 11,"机械盘排行未显示");
            render(win,"io",1110,759);
            ((ComboBox)win.FindName("Drives")).SelectedIndex = 0;
            Wait();
            render(win,"io-cross",928,620);
            ((ListBox)win.FindName("Layers")).SelectedIndex = 1;
            ((ListBox)win.FindName("Periods")).SelectedIndex = 2;
            Wait();
            render(win,"io-disk",1110,759);
            win.Close();
            string rec = DailyExporter.RecordFile(root,today,ssd.Serial);
            Directory.CreateDirectory(Path.GetDirectoryName(rec));
            File.WriteAllLines(rec,Enumerable.Range(0,3).Select(i => System.Text.Json.JsonSerializer.Serialize(
                new RecordEntry { Time=now.AddMinutes(30*i),IntervalSeconds=1800,SessionId=1,WriteBytes=6e9+i*1e9,
                    ReadBytes=8e9+i*2e9,TempC=33+i,CpuTempC=40+i,GpuTempC=49+i })));
            var history = new ChartWindow(ssd);
            Wait();
            var label = ((TextBlock)history.FindName("IntervalWriters")).Text;
            Check(label.Contains("Studio.exe") && label.Contains("09:30") && label.Contains("10:00") &&
                label.Contains("物理磁盘"),"采样区间写入排行错误 " + label);
            render(history,"io-history",1256,780);
            history.Close();
            Console.WriteLine("两层隔离、机械盘、50 MB 边界、只读进程、丢失事件、90 天清理、日报、排行和跨盘对比通过。");
        }
        finally { App.Settings = old; SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
