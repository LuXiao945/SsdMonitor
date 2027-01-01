# SsdMonitor

Windows SSD 监测工具，使用 C#、WPF 和 .NET 9 开发。它定时读取 NVMe 或 SATA 硬盘的 SMART 数据，记录读写量、温度及采样时资源占用最高的进程，按月导出 Excel 汇总。

![历史趋势窗口，使用模拟数据展示同步选点和每日读写分布](docs/history.png)

## 查看历史

在硬盘卡片上打开“历史图表”。移动鼠标可同时对照硬盘、CPU、GPU 温度和读写量，单击可固定时间点，按 Esc 取消固定。六张图共用时间轴，同步缩放和平移。

关机和缺测期间的采样曲线会断开。每日写入量用一条覆盖当天的水平线表示，今天的数值随采样更新。右侧两个环形图分别统计每日写入量和读取量。

## 从源码运行

在 Windows x64 上安装 .NET 9 SDK，在仓库根目录执行以下命令。

```powershell
dotnet run --project src/SsdMonitor.csproj -c Release
```

如需生成单文件主程序和 Windows 10 任务栏组件，可以分别发布到以下目录。运行主程序需要 .NET 9 桌面运行时。

```powershell
dotnet publish src/SsdMonitor.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o bin/app
dotnet publish src/SsdBand/SsdBand.csproj -c Release -r win-x64 --self-contained false -o bin/app/band
```

## 温度与隐私

- 在支持的 Intel 平台上，程序会尝试临时加载内置的 PawnIO 签名驱动，Windows 可能请求管理员授权。退出托盘程序时会释放本次创建的测温设备。详见[驱动来源与许可](src/ThirdParty/PawnIO/说明.txt)。
- GPU 温度取自显卡驱动。传感器不可用时，对应数值留空。
- 本地记录可能包含硬盘序列号和进程名。分享诊断信息前请先检查隐私数据。上图由模拟数据生成。

更多操作见[使用说明](使用说明.txt)和[开发工具说明](tools/README.md)。
