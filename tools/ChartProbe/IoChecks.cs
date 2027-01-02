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

    private static void CheckFileOrigins()
    {
        var origins = new FileOriginTracker();
        origins.Open(10, 1, 500, "explorer.exe", 100, 0);
        Check(origins.Resolve(10, 20, 4, 100, 1) == null, "未确认打开的文件被认领");
        origins.Complete(1, false);
        Check(origins.Resolve(10, 20, 4, 100, 2) == null, "打开失败仍保留来源");
        origins.Open(10, 2, 500, "explorer.exe", 100, 3);
        origins.Complete(2, true);
        Check(origins.Resolve(10, 20, 4, 100, 4) == "explorer.exe" &&
              origins.Resolve(11, 20, 4, 100, 4) == null, "系统代写未按打开实例区分");
        origins.Open(10, 3, 501, "other.exe", 100, 5);
        origins.Complete(3, true);
        Check(origins.Resolve(10, 20, 4, 100, 6) == "other.exe", "对象复用仍保留旧来源");
        Check(origins.Resolve(10, 20, 500, 100, 7) == null &&
              origins.Resolve(10, 20, 4, 100, 8) == null, "共享文件对象误判");
        origins.Open(11, 4, 500, "explorer.exe", 100, 9);
        origins.Complete(4, true);
        origins.Close(11);
        Check(origins.Resolve(11, 20, 4, 100, 10) == null, "已关闭文件被认领");
        void Read(ulong irp, string name) => origins.BeginTransfer(20, 55, irp, false, true, 1, name, 4096, 11);
        string Consume(int disk = 1) => origins.Transfer(20, 55, false, true, disk, 4096, 12);
        Read(5, "explorer.exe");
        Read(6, "explorer.exe");
        Check(Consume() == "explorer.exe" && Consume() == "explorer.exe" && Consume() == null,
            "并发预读归属或字节上限错误");
        origins.Complete(6, true);
        origins.Complete(5, true);
        Read(7, "explorer.exe");
        Check(Consume(0) == null, "预读跨盘误判");
        origins.Complete(7, true);
        Read(8, "explorer.exe");
        Read(9, "other.exe");
        Check(Consume() == null, "混合来源的预读误判");
        origins.BeginTransfer(21, 55, 10, true, false, 0, "explorer.exe", 4096, 13);
        Check(origins.Transfer(21, 55, true, false, 0, 4096, 14) == "explorer.exe",
            "目标盘直接写入未追溯");
        Console.WriteLine("复制代写、文件对象复用、关闭、共享、跨盘与并发预读测试通过。");
    }

    private static void CheckWriteBack()
    {
        var cache = new WriteBackTracker();
        void Write(long offset, string owner = "steam.exe") => cache.Record(7, 42, 3, owner, offset, 4096, 1);
        void Flush(long offset, long size = 4096, double now = 2) => cache.Begin(7, 42, 10, 11, offset, size, now);
        string Transfer(int disk = 3, long size = 4096, double now = 3) => cache.Consume(7, 10, disk, size, now);
        Write(4096); Write(0); Write(8192);
        Flush(4096,8192);
        Check(cache.Consume(7,12,3,4096,3)==null && Transfer()=="steam.exe" && Transfer()=="steam.exe" &&
            Transfer()==null,"回写拆分、线程或重复归属错误");
        Flush(0);
        Check(Transfer()=="steam.exe","乱序回写丢失");
        Write(0); Flush(0);
        Check(Transfer(2)==null,"不应跨盘归属");
        Write(0); Flush(0); cache.End(11);
        Check(Transfer()==null,"已结束请求被复用");
        Write(0); Flush(4096);
        Check(Transfer()==null,"未写入的范围被认领");
        Write(4096,"other.exe"); Flush(0);
        Check(Transfer()==null,"共享文件误归属");
        cache.Forget(7); Write(0); Flush(0,4096,130000);
        Check(Transfer(now:130001)==null,"过期写入误归属");
        Write(0); cache.Begin(7,43,10,11,0,4096,2);
        Check(Transfer()==null,"文件标识复用误归属");
        Write(0); Write(8192); Flush(8192,8192);
        Check(Transfer()==null,"未完整覆盖的回写误归属");
        Flush(0);
        Check(Transfer()=="steam.exe","文件尾回写导致无关区间丢失");
    }

    internal static void Run(Action<Window, string, int, int> render)
    {
        CheckFileOrigins();
        CheckWriteBack();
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
            var delayed = Item(1,"steam.exe",25_000_000,now,IoLayer.Disk);
            delayed.Amount.CachedWrite = 20_000_000;
            Save(delayed);
            Save(delayed with { Key = delayed.Key with { Minute = delayed.Key.Minute + 1 } });
            var steam = IoStore.Query(settings,today,end,IoLayer.Disk,hdd.Serial,"steam.exe").Single();
            Check(steam.Write == 50_000_000 && steam.CachedWrite == 40_000_000 &&
                IoStore.Query(settings,today,end,IoLayer.Disk,hdd.Serial,"steam.exe",true).Sum(r=>r.CachedWrite)==40_000_000,
                "缓存回写跨分钟或日汇总错误");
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
                    wb.Worksheet("物理磁盘").RowsUsed().Any(r=>r.Cell(4).GetString()=="steam.exe" &&
                        r.Cell(5).GetDouble()==50 && r.Cell(10).GetDouble()==40) &&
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
            ((ComboBox)win.FindName("Drives")).SelectedIndex = 2;
            Wait();
            Check(grid.Columns.Count == 7,"物理磁盘缺少回写列");
            render(win,"io-cache",1110,759);
            win.Close();
            string rec = DailyExporter.RecordFile(root,today,ssd.Serial);
            Directory.CreateDirectory(Path.GetDirectoryName(rec));
            string longName = new string('W', 180) + ".exe";
            Save(Item(0,longName,5_000_000_000,now.AddMinutes(10)));
            File.WriteAllLines(rec,Enumerable.Range(-1,4).Select(i => System.Text.Json.JsonSerializer.Serialize(
                new RecordEntry { Time=now.AddMinutes(i < 0 ? -240 : 30*i),IntervalSeconds=1800,SessionId=i < 0 ? 0 : 1,
                    Leaders=i == 1 ? new ProcessLeaders(longName,longName,longName) : null,WriteBytes=6e9+i*1e9,
                    ReadBytes=8e9+i*2e9,TempC=33+i,CpuTempC=40+i,GpuTempC=49+i })));
            var history = new ChartWindow(ssd);
            var rootPanel = (FrameworkElement)history.Content;
            var chart = (ChartModelBuilder.HistoryCharts)history.DataContext;
            var bar = (Border)history.FindName("IntervalWritersBar");
            string Text(string name) => ((TextBlock)history.FindName(name)).Text;
            double[] Layout()
            {
                var size = new Size(rootPanel.Width,rootPanel.Height);
                rootPanel.Measure(size);
                rootPanel.Arrange(new Rect(size));
                rootPanel.UpdateLayout();
                var bounds = bar.TranslatePoint(new Point(),rootPanel);
                return new[] { bounds.Y, bar.ActualHeight, ((Grid)history.FindName("HistoryPlots")).ActualHeight }
                    .Concat(chart.Trends.SelectMany(m => new[] {m.PlotArea.Top,m.PlotArea.Height,m.PlotArea.Width})).ToArray();
            }
            void PointAt(int minute, bool pin = false)
            {
                var model = chart.Temp;
                var x = model.Axes[0].Transform(OxyPlot.Axes.DateTimeAxis.ToDouble(now.AddMinutes(minute)));
                history.InspectPoint(model,new Point(x,model.PlotArea.Center.Y),pin);
            }
            render(history,"io-loading",1256,780);
            var baseline = Layout();
            Wait();
            Check(Text("FileWriters").Contains("Studio.exe") && Text("DiskWriters").Contains("Studio.exe") &&
                Text("WriterPeriod")=="09:30–10:00","采样区间写入排行错误 " + Text("WriterPeriod"));
            Check(baseline.SequenceEqual(Layout()),"加载结束导致绘图区跳动");
            render(history,"io-history",1256,780);
            foreach (var (w,h) in new[] { (1256,780), (956,644) })
            {
                render(history,"io-history-"+w,w,h);
                var initial = Layout();
                Check(initial[1] == 56 && chart.Trends.All(m => m.PlotArea.Height > 0),"写入排行或曲线高度异常");
                for (int j=0;j<32;j++)
                {
                    PointAt(new[] {30, -120, 0, 60}[j%4]);
                    Check(initial.SequenceEqual(Layout()),"快速滑动时绘图区尺寸或位置变化");
                    Check(Text("FileWriters") != "…","已预读的相邻区间重复加载");
                }
                PointAt(30,true);
                Check(Text("FileWriters").Contains(longName) && Text("CpuName")==longName &&
                    initial.SequenceEqual(Layout()),"长进程名或固定选点导致抖动");
                PointAt(30,true);
                PointAt(-240);
                Check(initial.SequenceEqual(Layout()),"未缓存区间加载时跳动");
                PointAt(60);
                Wait();
                Check(Text("WriterPeriod") == "09:30–10:00" && Text("FileWriters").Contains("Studio.exe") &&
                    initial.SequenceEqual(Layout()),"快速移回已有采样时显示了旧排行");
                PointAt(-240);
                Wait();
                Check(Text("FileWriters")=="无达标明细" && initial.SequenceEqual(Layout()),"空排行导致抖动");
                PointAt(60);
            }
            Console.WriteLine("常规及最小窗口快速滑动、加载、空档、长名称及固定选点，六图和排行几何尺寸保持不变。");
            history.Close();
            Console.WriteLine("两层隔离、机械盘、50 MB 边界、只读进程、丢失事件、90 天清理、日报、排行和跨盘对比通过。");
        }
        finally { App.Settings = old; SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
