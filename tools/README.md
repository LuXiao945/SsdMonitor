# SSD 硬盘监测开发工具

这里存放开发测试工具、依赖原件及调试资料，日常监测无需运行这些工具。原开发目录中的发行包、历史备份、安装程序和调试日志仅在本地保留。

## 按问题查找工具

| 子文件夹 | 用途 | 适用场景 |
| --- | --- | --- |
| [ChartProbe](ChartProbe/) | 图表、界面和采样回归测试 | 检查六图时间轴、关机断线、每日写入横线、读写分布、进程选点、温度记录及驱动资源。默认使用模拟数据，并在构建输出目录生成 PNG 预览。 |
| [UpdateProbe](UpdateProbe/) | 一键更新进程测试 | 在独立的测试目录模拟替换、重启和启动失败回退，核对配置和记录。测试程序不包含监测与驱动代码。 |
| [SmartProbe](SmartProbe/) | 硬盘 SMART 读取诊断 | 硬盘未识别、温度或读写量缺失时，检查 Windows 磁盘枚举、NVMe 健康日志、SATA SMART 属性及设备访问错误。 |
| [NvmeIdProbe](NvmeIdProbe/) | NVMe 身份标识核对 | 对照 Windows 返回的序列号、控制器 SN、型号、固件版本、命名空间 NGUID 和 EUI-64，排查同一硬盘被识别为两块盘的问题。 |
| [SerialMigTest](SerialMigTest/) | 历史数据迁移测试 | 在临时目录用模拟数据验证旧序列号迁移，检查配置、任务栏选择、记录、导出标记和 Excel 月报。 |
| [CpuSensor](CpuSensor/) | CPU 测温依赖原件 | 保存 PawnIO 驱动和模块的官方源代码压缩包、模块发布包及原始安装程序，供核验来源和更新依赖。v1.4.0 已内置驱动，无需单独运行安装程序。 |
| `SsdBand-20261228-original`（本地） | Windows 10 任务栏组件备份 | 保留当时的 SsdBand DLL、调试符号及上一版副本，供对照和回退。当前加载的组件位于项目根目录的 `band`。 |
| `调试资料`（本地） | 版本调试符号和历史日志 | `SsdMonitor-1.4.0.pdb` 用于定位对应版本的报错行号，`band_unreg.log` 用于排查任务栏组件取消注册问题。后续卸载操作可能在根目录生成新日志。 |

## 运行测试

在 Windows 上安装 .NET 9 SDK 后，从项目根目录运行所需命令。各项目的 `bin` 保存构建结果，`obj` 保存中间文件。

| 操作 | PowerShell 命令 |
| --- | --- |
| 模拟采样和窗口预览 | `dotnet run --project tools/ChartProbe -c Release` |
| 短暂显示预览窗口，检查玻璃标题栏顶边、拖动和缩放区域、双击和窗口按钮，不启动监测 | `dotnet run --project tools/ChartProbe -c Release -- --test-chrome` |
| 实测双层进程读写和管理员辅助进程通信，需要管理员权限。在测试目录临时写入 8 MiB，不加载测温驱动 | `dotnet run --project tools/ChartProbe -c Release -- --test-io` |
| 实测关闭文件后系统缓存回写的进程归属，需要管理员权限。临时写入 64 MiB，不加载测温驱动 | `dotnet run --project tools/ChartProbe -c Release -- --test-cache` |
| 使用 Windows 复制接口验证系统预读、代写和缓存回写的归属。需要管理员权限，在测试目录生成并复制 64 MiB 临时文件，不加载测温驱动 | `dotnet run --project tools/ChartProbe -c Release -- --test-copy` |
| 只读检查 GitHub 最新正式版，不启动监测程序 | `dotnet run --project tools/ChartProbe -c Release -- --test-update` |
| 下载并校验 GitHub 最新发行包，不运行下载的程序 | `dotnet run --project tools/ChartProbe -c Release -- --test-update-download` |
| 验证替换重启、失败回退及配置保留 | `& .\tools\UpdateProbe\Test.ps1` |
| 只读检查各物理盘 SMART、阈值和温度，不启动记录或测温驱动 | `dotnet run --project tools/ChartProbe -c Release -- --test-smart` |
| 序列号迁移测试 | `dotnet run --project tools/SerialMigTest -c Release` |
| 读取本机 SMART | `dotnet run --project tools/SmartProbe -c Release` |
| 读取本机 NVMe 标识 | `dotnet run --project tools/NvmeIdProbe -c Release` |
| 检查本机温度和进程采样 | `dotnet run --project tools/ChartProbe -c Release -- --live` |
| 用两个模拟温度图标验证 Windows 托盘的创建、更新与移除 | `dotnet run --project tools/ChartProbe -c Release -- --test-tray` |
| 验证驱动加载、测温及退出清理 | `dotnet run --project tools/ChartProbe -c Release -- --test-temperature-device` |

最后一项需要管理员权限，会临时加载驱动并采样三次。已有其他程序使用 PawnIO 时请跳过。硬盘诊断的输出可能包含真实序列号，分享日志前请先遮盖。

## 项目其他目录

- [src](../src/) 保存主程序、任务栏组件和编译时嵌入的资源。请保留 `src/Native` 和 `src/ThirdParty` 的位置。
- 本地的 `发行包` 存放可交付的升级 ZIP，`发行包/历史版本备份` 存放仅含旧版 EXE 和 PDB 的回退包。
- 本地的 `存档点` 保存开发快照，说明中的路径反映存档当时的布局。
