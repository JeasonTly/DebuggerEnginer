# ROM定制更名与「驱动分析」模块 — 开发计划

- **文档状态**：2026-12-01 已定稿（含工程落地边界约定）
- **目标版本**：`0.6.1` → `0.6.2`（代码落地后同步更新 `Directory.Build.props` 与 `installer/TestEngineer.iss` 并执行 `scripts/publish.ps1`）
- **关联文档**：`PRODUCT.md`、`DESIGN.md`、`docs/development-plan.md`

---

## 1. 背景与需求范围

面向 Android 底层驱动、BSP 与硬件测试工程师，在现有 `TestEngineer` 工作台中完成两项调整：

1. **导航更名**：将原左侧导航项 **「开发者选项」更名为「ROM定制」**（保留原有的图片处理、开机动画、生成预置包、应用分析、重新签名全部能力）。
2. **新增一级模块「驱动分析」**：支持以下 5 大类驱动级诊断与调试能力，并在页内集成**底部可折叠驱动终端抽屉**：
   - **GPIO 状态**：在 debug 版本下查看可枚举的 GPIO 及其占用者，按可用来源补全方向、电平、上下拉和 IRQ 标记，支持筛选与快照对比。
   - **总线与驱动（I2C / SPI）+ 内核日志与启动状态**：
     - 查看 I2C、SPI 总线下挂载的设备、设备树 `compatible`、已绑定的 `driver`、绑定状态及有证据关联的节点（`/dev/*`、`input`、`iio`、`misc` 等）；
     - 实时流式查看内核日志（`dmesg -w` 或独立的 `/dev/kmsg` 读者），查看系统启动状态与 `devices_deferred`（延迟 probe 驱动）。
   - **TP（触控 / Input）**：查看挂载的 Input 设备列表（自动识别触控屏与按键），流式执行 `getevent -lt` 实时观察报点事件。
   - **Sensor（传感器）**：通过 `dumpsys sensorservice` 解析传感器列表、当前 激活状态、近期样本与注册历史，可识别时关联客户端。
   - **Audio（音频 / TinyALSA）**：查看声卡与 PCM 挂载状态（`/proc/asound/*`、`/dev/snd/*`），解析并修改 `tinymix` 控件值（含快照对比），通过 `tinyplay` / `tinycap` 配合前置 `tinymix` 通路指令完成播放与录制闭环。

---

## 2. 现有代码库基线与强约束（供评审参考）

评审时请结合本仓库已有的架构边界：

1. **工程分层与依赖方向**
   - `TestEngineer.Core`：纯领域模型、服务接口、纯文本解析器與算法（**严禁引用 WPF 或进程 API**，便于 100% 单元测试覆盖）。
   - `TestEngineer.Adb`：基于 `IAdbProcessRunner` 的设备采集、脚本下发、流式会话控制。
   - `TestEngineer.Infrastructure`：本地路径 `AppPaths`、历史持久化 `ConsoleHistoryStore`、环形日志缓冲 `BoundedLogBuffer`。
   - `TestEngineer.UI`：`DESIGN.md` 浅/深双主题令牌（`Dark.xaml` / `Light.xaml`）与 `Common.xaml` 矢量图标、按钮样式。
   - `TestEngineer.Desktop`：WPF 页面、ViewModel（`CommunityToolkit.Mvvm`）、DI 注册（`App.xaml.cs`）。
2. **编译与依赖约束**
   - `.NET 10`（`net10.0-windows`），开启 `<Nullable>enable</Nullable>`、`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`、`<AnalysisLevel>latest</AnalysisLevel>`、`<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>`。
   - **不引入新的第三方 NuGet 包**（图表、音频测试波形生成、解析器均用 .NET 标准库与原生 WPF 实现）。
3. **进程执行基线**
   - `AdbProcessRunner` 使用 `ProcessStartInfo.ArgumentList` 直接启动 `adb.exe`（不经本机 `cmd.exe`），支持 `onStdout` / `onStderr` 按行流式回调（含 80ms 末行刷出），取消或超时时调用 `process.Kill(entireProcessTree: true)` 终止宿主机进程树。当前实现默认超时 30 秒，即使启用回调仍将完整输出累积到 StringBuilder；长流执行要求见第 6 节。
4. **UI 与布局基线（`DESIGN.md`）**
   - 主窗口三栏固定：`左侧折叠导航（展开 168 / 折叠 56） | 中间工作区（MinWidth=300） | 右侧常驻投屏（240–720）`。
   - 最小窗口 `1100×700 DIP`：当左侧展开（168）且右侧投屏横屏加宽（480）时，中间工作区仅剩约 `440–620 DIP`，因此**驱动分析页顶部工具栏必须支持紧凑折行，禁止写死超宽水平单行**。
   - 禁止硬编码颜色（终端黑底除外，统一用 `Brush.Console*` 或 `Brush.*` 动态资源）；禁止使用 Emoji 作为图标；状态表达必须「文案/符号 + 语义色」双通道。

---

## 3. 已确认的交互与架构决策

| 编号 | 决策点 | 已确认方案 | 理由 |
| --- | --- | --- | --- |
| D1 | 原「开发者选项」处理 | 导航文案与首页标题改为 **「ROM定制」**；保留 `DeveloperPage` / `DeveloperPageViewModel` 类名与内部功能不变 | 避免无意义的大量重命名 diff，同时让「ROM 静态包定制」与「运行时驱动分析」职责边界清晰 |
| D2 | 左侧导航顺序 | `设备信息 → 应用管理 → 文件管理 → 调试指令 → 控制台 → 远程投屏 → ROM定制 → 驱动分析 → 定位日志 → 关于` | 紧挨「ROM定制」，符合底层工程师动线；`PageActiveConverter` 按 `<Param>Page` 前缀匹配，新增 `Driver` → `DriverPage` 无前缀冲突 |
| D3 | 驱动分析内部导航 | 单页内设「顶部权限环境条 + 6 个紧凑分段页签（`Button.Segment`） + 中部模块工作区 + 底部可折叠终端抽屉」 | 切换子模块时不断开正在运行的后台流（如一边跑 `dmesg -w` 一边切去看 `I2C` 或 `Audio`） |
| D4 | 控制台复用方式 | 提炼可复用的终端视图与会话组件；驱动分析底部内嵌**可折叠 + `GridSplitter` 可调高**的终端抽屉，默认 **`Device Shell` 直通模式** | 原 `ConsolePage` 为宿主机 `adb` 参数模式，不支持 `\|` 与 `>`；驱动调试高频依赖设备端 `dmesg \| grep`、`echo 1 > /sys/...`、`i2cdetect`，直通设备 `sh -c` 可原生支持管道和重定向 |
| D5 | 终端历史隔离 | 原控制台继续用 `console-history.txt`；驱动终端使用独立的 `driver-shell-history.txt` | 避免宿主机 `adb ...` 命令与设备内裸 `shell` 命令（如 `tinymix 12 1`）混杂在同一历史列表中 |
| D6 | 原生二进制边界 | **不随包引入交叉编译 C/C++ 二进制**；仅在设备自带 `gpioinfo` 时调用 chardev line-info，否则走 `debugfs + pinctrl + sysfs` 只读合并链 | 保持纯托管 .NET 工程零交叉编译负担，同时满足 4.4–6.x 实机只读探测契约 |
| D7 | 音频通路事务语法 | Audio 页前置通路步骤仅接管可解析目标控件的结构化 `tinymix` 赋值项以实现原值备份与回滚；任意复杂 shell 语句交由底部驱动终端执行 | 保证回读与恢复确定可靠，不在 Audio 页内实现通用 Shell 事务解释器 |
| D8 | 关窗收尾与取样节奏 | 驱动页异步收尾挂入 `MainWindow.OnClosing`（`_closeGate` 门控 + 硬超时，录音中关窗先弹确认），禁止在 `Dispose` 同步阻塞；页头提供「导出驱动诊断原始样本包」，未插齐的目标板不阻塞构建出包，在验收表如实标注状态 | 避免 UI 关窗死锁，兼顾仓库改码即打包规范与后续多芯片板级持续补样 |

---

## 4. 模块与代码落点设计

```text
src/
  TestEngineer.Core/
    Abstractions/
      Abstractions.Driver.cs          # IDriverAnalysisService 与流式/一次性采集契约
    Models/
      DriverModels.cs                 # 权限环境、GPIO、I2C/SPI、Boot、Input、Sensor、Audio 模型
    Drivers/                          # 纯逻辑解析器与生成器（零外部依赖，可独立单测）
      GpioOutputParser.cs             # gpiochip 行信息、pinctrl 与 BSP 输出按字段合并，比较快照
      BusDeviceParser.cs              # i2c / spi sysfs 采集报文解析
      KernelBootParser.cs             # init.svc / devices_deferred / dmesg 错误摘要解析
      InputDeviceParser.cs            # /proc/bus/input/devices + getevent -pl 解析与 TP 判定
      SensorServiceParser.cs          # dumpsys sensorservice 列表、激活、近期样本与注册历史分段解析
      TinyAlsaParser.cs               # /proc/asound/* 与 tinymix 列表/详情解析 + 快照对比
      WavToneGenerator.cs             # 生成测试音；按 RIFF chunk 校验录音，在副本修复可确定的长度
  TestEngineer.Adb/
    DriverAnalysisService.cs          # 设备端复合探测脚本、流式 dmesg/getevent、tinyplay/tinycap 编排
    DeviceShellHelper.cs              # sh -c 安全单引号转义：' -> '\''
  TestEngineer.Infrastructure/
    Paths/AppPaths.cs                 # 新增 DriverShellHistoryFilePath ("driver-shell-history.txt")
  TestEngineer.UI/
    Themes/Common.xaml                # 新增 Icon.Nav.Driver（芯片引脚矢量图标，24×24 视口）
  TestEngineer.Desktop/
    Controls/
      TerminalDrawerControl.xaml(.cs) # 可复用终端面板（输出框 + 模式切换 + $/# 输入 + 历史）
    ViewModels/
      TerminalSessionViewModel.cs     # 通用流式命令会话（供 ConsolePage 与 DriverPage 复用或共享内核）
      DriverPageViewModel.cs          # 驱动分析主 VM（管理设备上下文、权限栏、子 VM 生命周期）
      Drivers/
        KernelBootTabViewModel.cs     # 子页签 1：实时内核日志 & 启动/defer 状态
        GpioTabViewModel.cs           # 子页签 2：GPIO 状态、筛选与电平跳变追踪
        BusDriverTabViewModel.cs      # 子页签 3：I2C / SPI 设备、绑定驱动与派生节点
        TouchInputTabViewModel.cs     # 子页签 4：Input 设备列表与实时 getevent
        SensorTabViewModel.cs         # 子页签 5：Sensor 列表、Active 连接、历史采样
        AudioTabViewModel.cs          # 子页签 6：声卡挂载、tinymix 读写对比、tinyplay/tinycap
    Views/
      DriverPage.xaml(.cs)            # 驱动分析主视图（6 子视图 + GridSplitter + 底部终端抽屉）
tests/
  TestEngineer.Core.Tests/
    Drivers/                          # 覆盖全部 6 类解析器与 WAV 生成/头修复的单元测试
  TestEngineer.Adb.Tests/
    DriverAnalysisServiceTests.cs     # Mock IAdbProcessRunner 测试脚本构造、回退链与取消逻辑
```

> **关于 `DriverPageViewModel` 拆分的说明**：5 大业务域 + 实时日志若全部塞进单个 ViewModel 会超过 1500 行，难以维护。按子页签拆分为 6 个高内聚的子 ViewModel，由 `DriverPageViewModel` 统一注入 `IDeviceContext`、当前权限状态与「回显到底部终端」回调。

---

## 5. 详细技术方案与边界处理

### 5.1 环境、采集结果与兼容范围

**设备端最低目标为 Linux 4.4。** 连接时读取 `uname -r` 完整字符串，另记 `getprop ro.build.version.sdk`、build fingerprint、SoC/板型、构建类型、shell UID、SELinux 状态及 boot ID（可读时）。Android API 级别、内核分支、厂商回移补丁和设备端工具版本分别记录。下表中的版本说明针对上游；实际选择依据设备探测结果。

| 上游内核范围 | GPIO 行信息入口 | 调试板上的补充来源 |
| --- | --- | --- |
| 4.4–4.7 | 上游尚无 GPIO chardev；枚举可读的 gpiochip sysfs 元数据和已导出的 line | 查已挂载 debugfs 中的 gpio、pinctrl；按 BSP 增补字段。若厂商回移了 chardev，再探测相应 ABI |
| 4.8–5.9 | 探测字符设备 v1 line-info 及可用的 gpioinfo | 工具缺失或 ABI 不兼容时，走同一只读回退链 |
| 5.10 及以后 | 优先探测 v2 line-info；仅有 v1 时按实际能力使用 | debugfs、pinctrl 仍用于补充驱动提供的字段 |

其他页签从相同的 4.4 基线开始探测。具体检查命令能否执行、节点能否打开以及返回格式；缺少新版选项或某个文件只影响相应能力。设备脚本使用系统 sh，先检查所需工具与选项，避免依赖 GNU 工具、固定 debugfs 挂载点或特定 Android 发行版本。

每项采集记录 serial、会话、时间、命令或路径、退出状态、stderr、原始输出及截断标记。字段区分已读取、读成功但为空、接口未提供、权限拒绝、格式未识别和传输失败。缺字段时保留同批其他成功项；刷新时显示数据时间，失败不能将旧值冒充新值。

保留用户显式触发的 adb root 与 SELinux 管理操作；常规诊断不改 GPIO/驱动状态。**例外**：GPIO/内核相关只读采集在发现 debugfs 未挂载时，允许 best-effort 执行 `mount -t debugfs none /sys/kernel/debug`（或 `/d`），因重启后未挂载会导致 `/sys/kernel/debug/gpio` 等节点整树不存在；挂载失败时提示需 `adb root` 后重试。root 请求绑定原 serial，协调当前流和投屏，限时等待同一设备重连，重查 UID 与逐项权限；adbd 拒绝或超时显示实际原因。录音或通路写入进行中时先结束本会话。改变 SELinux 前确认并读回结果。

### 5.2 内核日志与启动状态

- 启动摘要分别展示 uptime、sys.boot_completed、可用的启动原因、init.svc.*、可读的 devices_deferred 以及原始 probe 错误行。一次 restarting 只记录当时状态，连续观测到重启或有日志证据再标为反复重启。deferred 列表为空、不可读、节点不存在分别显示。
- 探测 dmesg 的跟随选项；可用时执行 `dmesg -w`，否则探测可独立读取的 `/dev/kmsg` 并解析记录边界和序号。均不可用时提供单次 dmesg 快照及原因。禁止自动接管单读者接口 /proc/kmsg。
- 保留多关键字过滤、暂停滚动、清屏与导出。默认导出标明覆盖时段、最早内核时间和丢弃计数。需要完整保存本次监听时，从开始即写入有大小上限的分段日志，磁盘不足时通知工程师。
- 重启抓取须显式确认并在原 serial 重连后校验 boot ID 或其他可得的重启证据。仅声明抓到了环形缓冲仍保留的时段。上一轮崩溃记录从可用的 pstore/ramoops 单列，缺失时标明；ADB 前或被覆盖的早期启动过程需板级 UART 等取证。

### 5.3 GPIO 状态

1. 按 5.1 枚举控制器；有兼容工具时读取 gpiochip 的 line-info，无工具时仍继续 4.4 只读路径。采集前先确认 debugfs 已挂载（`/proc/mounts`）；若未挂载则尝试 `mount -t debugfs none /sys/kernel/debug`（失败再试 `/d`），成功后再读 `gpio`、`pinctrl/*/pinmux-pins`、`pinconf-pins` 等；挂载失败时在状态栏给出 `mount -t debugfs none /sys/kernel/debug` 提示。旧 sysfs 的 gpiochip*/base、ngpio、label 可补充控制器范围；gpioN 只覆盖已导出的线。避免为显示电平申请、导出或改变线路。
2. 按字段合并，保留来源。标识优先用控制器设备路径与片内 offset；旧全局编号仅在该快照的 base、范围都明确时换算。pin 编号与 GPIO offset 仅依据可核实的映射关联。分别记录 line name、consumer、方向、active-low、输入读值 DIN、输出锁存 DOUT、bias、mux 和驱动报告的 IRQ 标记。不能取得电平时显示“未提供”。不同来源冲突时保留双方读数。
3. 保留原文、筛选和关闭/1/2/5 秒刷新。在同设备和同一次启动内比较相邻快照，显示“两次采样间变化”；低频轮询不能用于计数边沿。避免重叠轮询。

| BSP 补充 | 命中依据及可解析字段 |
| --- | --- |
| 高通 MSM/TLMM | 在 gpio/pinctrl 输出中识别控制器和字段；可补 mux、上下拉、驱动强度与驱动报告电平。按样本识别旧版和新版布局 |
| MTK | 探测 BSP 提供的 mt_gpio 或 soc.gpio 等只读候选；按表头与样本解析 MODE、DIR、DIN、DOUT、PULL，未知紧凑布局保留原文 |
| 展锐 SPRD/UNISOC | 优先现有 pinctrl 实例下的 pinmux-pins、pinconf-pins，补充实际可见的复用和配置。电平另找 gpio 控制器的明确输出，未取得板级样本的私有接口标为待验证 |

### 5.4 I²C / SPI 总线、绑定与节点

通过一次或少数几次只读 adb shell 批量采集，分开记录每个属性读取结果。枚举 `/sys/bus/i2c/devices`、`/sys/bus/spi/devices`；I²C 区分适配器、MUX 下游逻辑总线与 client，SPI 区分控制器（可辅查 /sys/class/spi_master）与 spiB.C。显示设备 ID、名称、modalias、可选的 DT compatible 字符串列表和 driver 链接。绑定判断基于外设的 driver 链接；父目录不可访问时不能推断未绑定。枚举仅代表内核已注册的设备。

从 /sys/class 和 /sys/dev/char 查找真实设备路径并回溯父链，将 input、iio、misc、leds、net、sound、spidev 等与总线设备关联。按解析后的具体路径去重，限制深度、节点数和输出量，避免递归跟随所有符号链接。优先用 uevent 的 DEVNAME、dev 的主次号及实际 /dev 项核对。无字符节点的 class 仍可列出；父链不足或存在多义时注明“归属未确认”，保留证据路径。对 MFD 中间层、仅 class 的设备和无节点但已绑定的设备单独验收。

保留搜索、绑定筛选、查看 sysfs 详情及日志关联。日常发现只读 sysfs。i2cdetect/i2cdump 仅在工具与适用地址确认后按需填入终端，执行由工程师另行确认；枚举时不发起总线探测或寄存器访问。

### 5.5 TP / Input

用 `getevent -lp` 一次性列能力，结合 /proc/bus/input/devices 和 /sys/class/input 的设备路径、名称及 handlers 建立列表。保留打不开节点的 stderr。MT 坐标轴、INPUT_PROP_DIRECT/POINTER、单点 ABS_X/Y 与 BTN_TOUCH，以及可用的 dumpsys input 映射共同辅助判断触摸屏、触摸板、按键/开关；证据不足标“触控候选”。

实时用 `getevent -lt /dev/input/eventX`，选项缺失时退回可用格式并保留原始码。提供指定设备或全部设备监听，展示轴范围、时间戳来源、原始事件和坐标过滤。原始流保留 ABS_MT_SLOT（存在时）、TRACKING_ID、SYN_REPORT 等分帧信息；过滤仅影响显示。重连后按身份重新匹配节点，不能沿用旧 eventX。

### 5.6 Sensor

首选 `dumpsys sensorservice`，按实际可识别的段落、handle 与连接信息解析。分别展示传感器列表、当前激活与可识别客户端、近期样本、注册/注销历史。支持一行及多行条目、段落重排和部分缺失。每个字段可回查原文；client UID、包名、采样周期仅在输出明确提供时显示。

Recent Sensor events 是有限缓存，显示原始事件时间、观察时间和值。保留 [value masked]、没有近期样本、值未更新等状态；Previous Registrations 只记录注册行为。手动刷新和可选低频轮询只读取现状。清单中存在但未激活的传感器可正常显示空样本；若未来需要主动采样，应另行设计显式 SensorManager 订阅，本期不依赖测试 APK。

### 5.7 Audio

1. 采集 /proc/asound/cards、/proc/asound/pcm 与 /dev/snd，核对声卡身份、控制节点、播放/采集端点及访问权限。选择 card/device 后，有 tinypcminfo 时读取 PCM 参数约束；否则列为未知，实际打开结果与错误原文可查。
2. 记录实际 tinyalsa 工具路径和帮助输出，通过只读操作判别传统 tinymix 位置参数及 controls/contents/get/set 两种语法，按已识别语法构造命令。支持读控件、搜索、详情、枚举及多通道值，带空格的控件名或枚举值作为一个参数。未知变体只展示原文。应用改值后回读，分别记录写入和回读结果。
3. 快照按声卡身份、控件名称、类型、值数量比较。跨板或重启后重新解析目标控件，存在同名歧义则只展示差异。保存可审核的通路步骤，逐项确认目标、保存原值、写入并回读。失败时停在该步，列出已改项及可显式恢复的值。仅自动管理可识别的 mixer 操作，自由终端命令另计。
4. 播放支持本地 PCM WAV 或原计划的 5 秒 1 kHz 测试音，先匹配端点方向、采样率、通道与格式，再应用已确认通路，用 tinyplay 播放。录音用 tinycap，探测到支持定长参数时优先自然结束。分别记录 mixer 回读、PCM 打开结果、工程师确认出声或录音有效信号。
5. 每次音频操作分配专属远端临时目录及文件，所有命令绑定原设备。启动时保存本会话的远端 PID、启动身份及文件路径；停止时核对身份，仅向该会话发结束信号，等待退出并确认文件可读后 pull。超时或掉线标为待回收，仅在原设备、原启动、身份匹配时继续；禁止按进程名批量终止。其他终端同时录音必须不受影响。
6. 拉取后按 RIFF/WAVE chunk 遍历 fmt、data 和附加块，验证边界、对齐、实际长度与帧大小。仅在布局可确定时修复副本并保留原件；截断帧、未知布局或长度无法确定时提供诊断。完成后复用 SavedFileNotice 定位结果。

---

### 5.8 底部嵌入式驱动终端抽屉（Embedded Driver Terminal Drawer）

1. **布局与尺寸自适应**
   - 位于 `DriverPage` 底部：
     - **折叠态（默认高度 34 DIP）**：单行紧凑条，左侧显示 `▸ 驱动终端 (Device Shell)` 与最近一条命令回显摘要，右侧快捷展开钮，几乎不占上方表格高度。
     - **展开态（默认 200 DIP，MinHeight 130 DIP，MaxHeight 420 DIP）**：上方带 5 DIP `GridSplitter` 可自由拖拽调节上下比例。
2. **双模式切换（默认 `Device Shell`）**
   - **`# Shell` 模式（默认）**：
     - 提示符显示 `#`（`uid=0` 时）或 `$`（`uid!=0` 时）。
     - 用户输入的整行命令 `rawCommand` 通过 `DeviceShellHelper.WrapSh(rawCommand)` 构造为 `["shell", "sh -c '...'"]`（或直接 `["shell", rawCommand]` 经 adb 传给设备端 `/system/bin/sh`）。
     - **原生支持**：管道 `dmesg | grep -iE 'i2c|tp'`、重定向 `echo 1 > /sys/class/leds/.../brightness`、环境变量与分号复合语句 `tinymix 10 1; tinymix 11 1`。
     - **交互式命令拦截**：拦截裸 `su`、`sh`、`top`（无 `-n`）等纯交互挂起命令或给予明确提示（例如 `top` 提示加 `-n 1` 或支持通过「中止」按钮随时结束流式输出）。
   - **`$ ADB` 模式（一键切换）**：
     - 复用现有 `IConsoleService` 词元解析器，方便偶尔在当前页直接敲 `pull /vendor/etc/audio_policy_configuration.xml D:\`、`root`、`remount` 等宿主机侧 `adb` 子命令。
3. **代码复用与联动**
   - 抽取 `TerminalSessionViewModel` 封装环形/流式缓冲刷新（`ScheduleOutputFlush`）、`CancellationTokenSource` 运行/中止切换、`↑`/`↓` 历史翻阅；`ConsolePageViewModel` 与 `DriverPageViewModel.Terminal` 共享同一套流式缓冲机制，不复制粘贴两套管道代码。
   - **GUI 操作命令回显开关**（默认开启）：上方子模块执行修改或探测命令（如 `tinymix -D 0 15 Speaker`）时，在终端输出区打印一行灰色回显 `[Audio] # tinymix -D 0 15 Speaker → OK`，并且各子模块支持「填入终端」按钮将复杂命令一键送到输入框微调。
   - **驱动专属快捷芯片**：`dmesg -w`、`devices_deferred`、`cat /d/gpio`、`i2cdetect -l`、`getevent -lp`、`tinymix`、`lshal`、`lsmod`。

---

## 6. 长流、切换设备与退出

短命令沿用现有 AdbProcessRunner 语义。新增专用流式入口或显式执行模式，共用进程启动、双管道读取和取消逻辑。长流不累计完整 stdout/stderr，不套用默认 30 秒总超时；有独立的启动/停止时限，安静的已启动监听可以持续运行。限制单行长度、读取队列及 UI 尾部容量，记录截断/丢弃；批量推送到 UI（约 100 ms），导出的范围须可见。

设备会话保存 serial、连接代次及可取得的 boot ID。切换设备、重启或断线后停止旧轮询，拒收迟到的 UI 回调。重新探测路径、声卡与 eventX，核对仍属原设备后再恢复只读采集；录音、播放、路由写入不能自动重放。绑定 serial 的停止/收尾也不能发给新选中的设备。与既有 scrcpy 重连协调，避免两处同时启动会话。

切换子页签时保留用户启动的监听；离开驱动页暂停定时刷新，显式启动的录音/日志继续，并能查看运行状态。正常关闭窗口时先异步回收本会话远端任务、完成可接收文件，再取消宿主机进程并释放 DI 资源。断线或强制退出无法确认远端状态时记录待核实，不向其他进程发信号。

## 7. 实施与验收

1. **先取样**。从高通、MTK、展锐各选择代表板，样本集至少覆盖一台实际 Linux 4.4 目标板和一种权限受限环境。同一块板可覆盖多个条件。每次记录板型、BSP/fingerprint、uname -r、SDK、权限、工具语法、命令、stdout/stderr 与退出码；对外共享前脱敏。原文样本可用于开发其他页签，缺少的板型或接口单列待验证。
2. **完成只读纵向流程**。从能力探测、设备绑定、原始输出、解析到六个页签逐项接通。保留原计划的导航更名、共享终端、独立历史、过滤/导出和现有控制台行为，核对 1100×700 DIP、两套主题、键盘操作及大列表虚拟化。Core 测试回放真机样本与异常样本，ADB 测试覆盖超时、参数转义、重连和取消。
3. **验证音频操作**。按已确认的板级通路验证播放、录制、提前停止、回读、恢复与断线收尾，再测试双会话隔离。保留测试文件和失败步骤。
4. **出具设备验收表后构建发布**。每行记录板型/BSP、内核、模块、探测来源、观察结果、限制和证据。区分真机通过、按设计降级、仅样本验证、未验证。实现阶段运行构建和测试，按届时仓库版本规则同步版本并执行发布脚本。

| 验收场景 | 应观察到的结果 |
| --- | --- |
| 4.4 板无 gpiochip 字符设备，debugfs 可读或受限 | 六页及终端可进入；已有线按来源展示，缺失电平保留未知；不触发 export 或写操作。高通 4.4 方向后的 mux 功能号不解析成电平 |
| 新内核有 gpiochip，MTK 列布局变化，展锐仅有 pinconf | 能按 ABI 和表头选择来源；配置、DIN、DOUT 分开；未知布局可查看原文 |
| 总线含 MUX、多层子设备、未绑定外设、只有 class 或权限受限 | 显示实际总线层级、绑定证据与节点归属；一次失败不抹掉其他记录 |
| 缓冲已覆盖、没有跟随选项、单次 restarting、前一启动 pstore | 分别显示日志时间范围、快照模式、瞬时状态、上次启动证据 |
| 长流运行超过 30 秒、持续高输出、静默、切机、adbd 重启 | 监听不因默认超时结束，缓冲内存有界；能停止，旧输出与远端停止操作不串设备 |
| 单点/多点屏与触摸板、重连后 event 编号变化 | 标注设备类型或候选；保留同步帧；重新选择本次枚举的节点 |
| Sensor 激活、注销后旧样本、值遮蔽和缺少段落 | 活跃与历史各自独立，遮蔽值保留状态，未解析段可查原文 |
| 两种 tinymix 语法、并发录音、含附加 chunk 或截断的 WAV | 目标正确、另一录音不受影响；记录可播放或有效采样的证据；无法可靠修复时保存原件 |

## 8. 接口与源码依据

版本标签表示参考源码所在版本。实际设备内核用 `adb -s <serial> shell uname -r` 核实。以下公开实现用于确认接口和识别变体，各 ODM BSP 的可用字段以设备验收表为准。

- [Linux 4.4 GPIO sysfs](https://raw.githubusercontent.com/torvalds/linux/v4.4/Documentation/gpio/sysfs.txt)、[GPIO 字符设备 v1](https://docs.kernel.org/userspace-api/gpio/chardev_v1.html)、[v2](https://docs.kernel.org/userspace-api/gpio/chardev.html)。
- 高通 MSM 对照 [Linux 4.4](https://raw.githubusercontent.com/torvalds/linux/v4.4/drivers/pinctrl/qcom/pinctrl-msm.c) 和 [Linux 6.12](https://raw.githubusercontent.com/torvalds/linux/v6.12/drivers/pinctrl/qcom/pinctrl-msm.c)；[MTK 旧 BSP 格式样例](https://android.googlesource.com/kernel/mediatek/+/android-mediatek-sprout-3.4-kitkat-mr2/drivers/misc/mediatek/gpio/mt6582/mt_gpio_debug.c)、[展锐 pinctrl 实现样例](https://raw.githubusercontent.com/torvalds/linux/v6.12/drivers/pinctrl/sprd/pinctrl-sprd.c)。
- [I²C sysfs 拓扑](https://docs.kernel.org/i2c/i2c-sysfs.html)、[/dev/kmsg ABI](https://www.kernel.org/doc/Documentation/ABI/testing/dev-kmsg)、[ramoops](https://docs.kernel.org/admin-guide/ramoops.html)。
- [AOSP getevent](https://source.android.com/docs/core/interaction/input/getevent)、[SensorService](https://android.googlesource.com/platform/frameworks/native/+/dec962bc0aeb487e19dddcd6d769a65248bd9a2e/services/sensorservice/SensorService.cpp)、[RecentEventLogger](https://android.googlesource.com/platform/frameworks/native/+/48475bf5310ecd71025ed8c134b30b49547604d9/services/sensorservice/RecentEventLogger.cpp)。
- [TinyALSA tinymix](https://github.com/tinyalsa/tinyalsa/blob/master/utils/tinymix.1)、[tinycap](https://github.com/tinyalsa/tinyalsa/blob/master/utils/tinycap.c)、[tinypcminfo](https://github.com/tinyalsa/tinyalsa/blob/master/utils/tinypcminfo.1)。
