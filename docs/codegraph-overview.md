# CodeGraph 初始化与工程导览

记录日期：2026-12-01。源码基线：`65c433a`，产品版本 `0.6.1`。本次只建立本地索引和工程导览，未修改产品代码。

## 索引状态

- 工具：本机 CodeGraph CLI `1.6.2`（`@colbymchenry/codegraph`）。
- 执行：在仓库根目录运行 `codegraph init --yes .`。
- 索引：`.codegraph/codegraph.db`，124 个文件、3,250 个节点、6,939 条关系。
- `codegraph status --json .` 返回 `state=complete`、`pendingRefs=0`、待同步文件数为 0，无需重建。
- 文件清单包含全部 121 个手写 C# 文件（src/tests/tools，排除 bin/obj）。XAML 本体未被索引；样式、绑定、布局仍须直接读取 XAML。生成的 MVVM 成员与运行时行为也不能仅靠静态调用图判断。
- `.codegraph/.gitignore` 由工具生成，数据库及临时文件不进入 Git。
- 已验证 `query MainViewModel`、`query NmeaLogAnalyzer`、`explore DeviceContext`、`explore ScrcpyMirrorSession`、`callers EnsureMirrorForCurrentAsync` 和 `callees ScanAsync` 可用。
- 本次使用 CLI；未修改全局 MCP 配置，未运行编译、单元测试、UI 或真机验收。

## 工程定位与模块

TestEngineer 是面向 Android 调试与测试工程师的 Windows 桌面工作台，采用 .NET 10、WPF、WPF-UI、CommunityToolkit.Mvvm 和 Microsoft.Extensions.Hosting/DI。

当前有设备信息、应用管理、文件管理、调试指令、控制台、远程投屏、开发者选项、定位日志、关于九个页卡，主窗口右侧常驻投屏。开发者选项已实现图片处理、开机动画、APK 预置包、应用分析与重新签名。

| 项目 | 职责与主要入口 |
| --- | --- |
| `TestEngineer.Desktop` | EXE 入口与 DI：`App.xaml.cs`；主窗口与页面；`MainViewModel` 协调设备切换、导航、投屏与录制；各页 ViewModel 承载任务流程 |
| `TestEngineer.UI` | WPF 共享主题、样式、图标与转换器 |
| `TestEngineer.Core` | 服务接口、设备/任务/文件模型、NMEA 解析与统计、APK Manifest、预置包、开机媒体等基础逻辑；无项目引用 |
| `TestEngineer.Infrastructure` | 配置与路径、控制台历史、工具定位、APK 签名，以及 NMEA 文件扫描和 KML/KMZ 轨迹输出 |
| `TestEngineer.Adb` | adb 进程、设备跟踪及当前设备上下文，设备信息/应用/文件/调试/控制台服务，输出解析器 |
| `TestEngineer.Mirror` | `IMirrorSession` 与实际注册的 `ScrcpyMirrorSession`，负责 scrcpy 进程、窗口句柄和会话状态 |
| 两个测试项目 | xUnit：Core/Infrastructure 逻辑与 ADB 服务、解析器、进程行为；含设备输出与 NMEA fixtures |
| `tools/device-helper` | Java 辅助程序，通过设备端 app_process 获取应用信息/图标 |
| `tools/NmeaBatchReport` | 额外的 NMEA 批量报告工具，不在主解决方案项目清单内 |

实际项目引用：Desktop → UI/Core/Infrastructure/Adb/Mirror；UI → Core；Adb/Mirror → Core/Infrastructure；Infrastructure → Core。

## 关键执行路径

1. **启动**：`App.OnStartup` → `AppPaths.Resolve/EnsureDirectories` → `BuildHost` → 应用主题 → 显示主窗口 → 异步启动 `IDeviceContext` 设备枚举。
2. **设备发现与切换**：`DeviceTracker` 以 `adb track-devices` 作为变化信号，防抖后用 `devices -l` 更新列表，失败时回退轮询；`DeviceContext` 保存当前选择并发出事件；`MainViewModel.OnCurrentChanged` 更新界面并调用 `EnsureMirrorForCurrentAsync`。
3. **设备操作**：页面 ViewModel → Core 服务接口 → Adb 服务 → `IAdbProcessRunner/AdbProcessRunner` → `adb.exe`。执行器使用 `ArgumentList`，支持流式输出、超时、取消与进程树回收；设备参数通过 serial 传入。
4. **投屏**：`MainViewModel` → `IMirrorSession/ScrcpyMirrorSession` → scrcpy 进程；`ScrcpyHwndHost` 通过原生 HWND/SetParent 嵌入窗口。当前采用外部 scrcpy 窗口托管，并非自行解码视频流。设备切换、重连、横竖屏、录制和退出回收跨越这三个位置。
5. **定位日志**：`NmeaPageViewModel.ScanAsync` → `INmeaLogAnalyzer/NmeaLogAnalyzer.ScanAsync` → 文件发现 → 限制最多四路并发的 `NmeaFileAnalyzer.AnalyzeFile` → 汇总；轨迹导出由 `KmlTrackWriter` 等实现。
6. **配置**：`AppSettingsService/JsonSettingsStore` 负责设置；安装模式使用 `%LocalAppData%/TestEngineer/TestEngineer/`；程序旁有 `portable.flag` 时使用程序目录的 `Data/`。

## 后续工作需注意

- `docs/development-plan.md` 包含“尚无源码、尚未建仓库”等历史描述，不能当作当前进度。优先检查源码、csproj、DI 注册和实测证据。
- `docs/driver-analysis-plan.md` 当前为未跟踪的待评审方案：源码仍是“开发者选项”，`AppPage` 中没有 Driver，也未找到 DriverAnalysis 符号。不要把“ROM定制更名/驱动分析”算作已实现。
- 设备相关修改应检查 serial 绑定、断连、取消和切换期间的旧任务结果；投屏修改还要核对 HWND、焦点、DPI、横竖屏和子进程退出。
- UI 修改须先读用户级 `C:/Users/Tuly/.cursor/DESIGN.md`，再结合项目 `DESIGN.md` 与已确认原型。本次只做源码理解，不作视觉评审。
- `Directory.Build.props` 开启 Nullable、警告即错误、锁文件恢复等规则。产品代码、安装脚本、随包资源改动需遵循 `.cursor/rules/version-bump.mdc`，同步两处版本并执行发布脚本；本次索引/文档改动不涉及该触发范围。
- 保留原有未跟踪的 `.cursor/` 与驱动分析方案；本次没有改动它们。

## 常用命令

在仓库根目录执行：

```powershell
codegraph status --json .
codegraph sync .
codegraph query MainViewModel --limit 5
codegraph explore DeviceContext --max-files 3
codegraph callers EnsureMirrorForCurrentAsync
codegraph callees ScanAsync
codegraph impact AdbProcessRunner
```

同名方法查询可能返回多个定义，按命令帮助使用文件路径进一步限定。日常修改后用 `sync`，需要全量重建时用 `codegraph index .`。

已有构建入口为 `scripts/build.ps1`（还原、编译、测试），发布入口为 `scripts/publish.ps1`（默认自包含 win-x64、Portable ZIP、可用时 Inno Setup）。`scripts/selftest-*.ps1` 和 `docs/selftest/` 提供既有真机/验收路径与历史证据，历史报告不代表本次已复测。
