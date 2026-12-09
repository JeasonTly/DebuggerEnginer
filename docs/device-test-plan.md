# 「整机测试」模块 — 开发计划

- **文档状态**：2026-12-09 定稿。第 0 阶段真机验证已完成，记录在 `docs/device-test-validation.md`。shell 改不了系统设置。阶段 1 的代码和单元测试已经落地。vivo 上插着 USB 的 30 分钟心跳已跑完：进程 23011 父进程一直是 1，900 行间隔最大 2.2 秒，boot_id 未变，adb 连接未断。2026-12-09 在 V3（`KKSTBF016882`，Android 13）上补了手机端各模块和 shell 的 CPU、内存短时证明，并在同一台机器上用运行器跑完一轮 5 分钟 CPU 加压，见验证记录里的「V3」一节。物理拔线仍然没测。
- **关联文档**：`PRODUCT.md`、`DESIGN.md`、`docs/development-plan.md`、`docs/localization.md`、`docs/packaging.md`
- **后续计划**：手机端测试 APK（GPU、APK 版音视频播放、录音、录像、传感器、GNSS、Wi-Fi、蓝牙、相机拍照比对）单独写在 `docs/device-agent-apk-plan.md`，在本计划第 1 阶段完成后开始。本计划在 APK 落地前保持不变
- **参考实现**：调试指令页的「Monkey + 性能监控」（`MonkeyPerfMonitor`、`MonkeyPerfAnalyzer`、`MonkeyMetricsParsers`、`TrendChart`）

---

## 0. 给实现方的硬性约定

1. **工作区规则**：工作区里有大量未提交的改动。不要提交，不要切换分支，不要 stash 或 reset。
   - **版本号和打包**（用户 2026-12-09 决定）：本模块开发期间，各阶段的改动都不加版本号，也不运行 `scripts/publish.ps1`。等本模块做到最终版本时，只加一次版本号，再打包一次。
   - 这一条在本模块范围内优先于 `.cursor/rules/version-bump.mdc` 里「每次改动都加版本号并打包」的要求。进位规则、两处版本号保持一致的要求不变。
   - 「最终版本」指计划内的阶段全部完成，或用户明确指定某个阶段作为交付版本。
2. **分层**（和现有代码一致）：
   - `TestEngineer.Core`：模型、接口、纯文本解析和算法，不引用 WPF 或进程 API。
   - `TestEngineer.Adb`：所有 adb 交互和手机端脚本。
   - `TestEngineer.Desktop`：页面、ViewModel（CommunityToolkit.Mvvm）和服务。
   - 依赖注入在 `App.xaml.cs` 里注册。
3. **本地化**：
   - C# 里的界面文字用 `Loc.T` 或 `Loc.F`。拼接句子用 `Loc.F($"...")`，切换语言时才会跟着刷新。
   - XAML 里用 `{DynamicResource Loc.<hash>}`。
   - 英文写到 `src/TestEngineer.Core/Localization/en.json`。规则见 `docs/localization.md`。
4. **交互**：不要用需要手动关闭的弹窗。完成、失败的结果用会自动消失的提示条（toast）或页内状态显示。只有破坏性操作的二次确认可以用确认框，例如内存压力会关闭后台应用、删除测试数据。
5. **质量门槛**：
   - 每个阶段结束时 `dotnet build` 必须 0 警告 0 错误，测试全部通过。
   - `DeviceOutputParsersTests.PackageList_RealDevice_SplitsPathAndName` 在本计划开始前就已失败，与本模块无关，不用修。
   - 每个阶段都要在真机（vivo V2531A，Android 16）上实际跑一遍，涉及断线续跑的阶段至少包含一次真实拔线。
6. **已知陷阱**：
   - Monkey 不能加 `--monitor-native-crashes`。手机上 tombstone 多时，Monkey 会在 30 秒左右被结束（退出码 137）。Native 崩溃改从 dropbox 和 logcat crash 缓冲区统计。
   - 同一台手机不要同时开两个 TestEngineer 投屏，两边的 scrcpy 会互相断开，每 1–2 秒重连一次。
   - 本机 `dumpsys dropbox` 的日期过滤参数无效，只能自己按列表行的时间过滤。
   - `/proc/pressure` 读不到（权限不足）。
   - `dumpsys battery` 里的温度单位是 0.1°C。
   - shell 启动的进程 `oom_score_adj` 是 -1000，子进程会继承，lmkd 不会回收它。运行器因此不容易被系统结束，但内存加压进程必须自己调高这个值，见 6.1。
   - 手机端脚本必须是 LF 换行。仓库的 `.editorconfig` 默认是 `crlf`，`core.autocrlf=true`，也没有 `.gitattributes`，新建的 `.sh` 默认会带 `\r`，在手机上执行会出错。处理办法见第 8 节。
   - 电脑和手机可能不在同一个时区（核对时电脑是 UTC-8，手机是 UTC+8）。凡是要和手机上的时间比较的地方，例如 dropbox 的列表行，都用手机自己的本地时间，不用电脑时间换算。
   - 现有代码（`FileManagerService.AsciiStageRoot`）拉文件时会先落到纯 ASCII 的临时目录再移动，以避开本地路径含非 ASCII 字符的问题。本模块拉文件时沿用这个做法。
   - 这台手机上 shell 用户读不到：GPU 频率节点、`/sys/class/power_supply/battery/` 下的 `current_now` 和 `voltage_now`、`/sys/block/zram0/mm_stat`、`/dev/snd/*`。电池电压和电量计数从 `dumpsys battery` 的 `voltage`、`Charge counter` 取。
   - 这台 vivo 上 `settings put`、`cmd settings put`、`content update` 都返回成功，但值不变。`screen_off_timeout` 试过多种数值，读回始终是 300000；亮度在自动模式下也写不进去。每次写入后必须读回。读回不一致就记一条事件，界面上说明拔线后可能按原来的超时灭屏。不要执行 `svc power stayon`，也不要改 `stay_on_while_plugged_in`：原值是 15，目前没有验证过能改回去的办法。
   - `cmd notification post` 能建通知，正文在位置参数里，`bigText` 是空的。这条通道会出声，所以只在开始和结束时各发一次，不要每 30 秒发一次。没有取消命令，结束时请用户自己划掉。
   - `setsid` 启动后，电脑端的 shell 必须马上返回。父 shell 不退出时，子进程的父进程不会变成 1。

## 1. 需求与用户决定

**需求：**
- 用户可以直接选择整机测试项并设定时长，测试结束后生成报告。
- 测试项：CPU 压力、内存压力、稳定性、音频、视频，以及第二批的扩展项。
- 原来「Monkey 指定一个应用」的方式偏向单个应用，作用有限。现有功能保留，但整机测试单独做成一个页面。
- **拔掉 USB 后测试要尽可能继续运行。** 重新连上后，要能正确获取状态、进度和断线期间的数据。

**用户已确认（2026-12-09）：**

| 事项 | 决定 |
|---|---|
| 手机端测试 APK | **暂时不做**。只用 shell 运行器加现有的 `device-helper.jar` |
| 测试期间屏幕常亮 | 可以 |
| 修改手机设置（屏幕超时、亮度、媒体音量等） | 可以，结束后必须恢复 |
| 视频丢帧只能统计整机，不能单独统计视频图层 | 可以接受 |
| 判定标准 | **没有绝对阈值**。报告给出实测数据、可调的提示线和基线对比，不判通过或不通过 |
| 媒体文件 | 支持手动指定，电脑上或手机上的文件都可以 |
| 时长 | 用户自己指定。实际测试一般不会特别长，上限定为 72 小时即可 |
| 录音测试 | **本期不做**。这台手机上 shell 用户打不开录音设备，后续考虑和手机端 APK 一起做（见 6.4） |
| 版本号和打包 | 开发期间不加版本号、不打包；到最终版本时加一次版本号并打包（见第 0 节） |

## 2. 已在真机上确认的能力（V2531A，shell 用户，不需要 root）

| 能力 | 结果 |
|---|---|
| `setsid`、`nohup`、`awk`、`sed`、`dd`、`yes`、`timeout` | 都有 |
| `setsid nohup sh -c '...' >/dev/null 2>&1 </dev/null &` 启动后结束 adb 会话 | 进程的父进程变成 1，继续运行到自己设定的截止时间 |
| `/proc/sys/kernel/random/boot_id`、`/proc/uptime` | 可读 |
| `dumpsys media.audio_flinger` | 能读到 `underruns`、`writeErrors`、`Total writes` |
| `dumpsys SurfaceFlinger --timestats -enable/-dump/-disable` | 能读到 `totalFrames`、`missedFrames` |
| `cmd notification post TAG TEXT` | 可用 |
| `/sdcard/Download` | 可写 |
| CPU 核数 | 8，分成 `policy0` 和 `policy6` 两个频率簇 |
| 原设置 | `screen_off_timeout=300000`，`stay_on_while_plugged_in=15` |
| shell 进程的 `oom_score_adj` | -1000 |
| 录音设备 `/dev/snd/*` | 打不开。节点属于 `system:audio`，权限 0660，shell 不在 `audio` 组；`tinymix` 报 `Failed to open mixer` |
| GPU 频率、电池电流和电压节点、zram 的 `mm_stat` | 读不到（权限不足） |
| `dumpsys battery` | 有 `level`、`temperature`、`voltage`、`Charge counter` |
| `/proc/vmstat` 的 `pgmajfault`、`pswpin`、`pswpout` | 可读 |
| timestats 计数器 | 测试前就已经在累计，所以只能看增量 |
| 媒体音量 | `cmd media_session volume --stream 3 --get` 可读，范围 0–15 |
| `dumpsys activity lru`、`dumpsys activity exit-info`、`dumpsys power` 的 `mWakefulness`、`cmd package resolve-activity --brief` | 可用 |
| 手机上的 shell | mksh R59。脚本不用 bash 专有语法 |

**第 0 阶段已经确认的限制**（详情在 `docs/device-test-validation.md`）：

- 脱离 adb 会话和重启 adb 服务后，进程父进程是 1，心跳继续。`kill -9` 运行器后，看门狗大约一分钟后把状态写成失败并退出。
- shell 改不了屏幕超时和亮度。看门狗的恢复命令能执行，但这次没有发生过真实的设置变化，所以还不能证明恢复有效。
- 子进程可以把自己的 `oom_score_adj` 写成 800。建议默认值用 850，`MemAvailable` 下限建议 768 MB。这两项都还没经过内存压测。
- 插着 USB 时，灭屏 5 秒和 30 秒后 `sleep` 按时回来。这不代表拔线后也这样。
- 通知、timestats 增量、已有视频的时长、设置/电话/短信的包名解析，都按验证文档里的结论做。安装器还要加上 `com.android.packageinstaller`，通话界面补充 `com.android.incallui`。
- 快门键在这台手机当前相机界面上拍的是照片，不是录像。

**还没确认：** 物理拔线后进程会不会被清掉，以及拔线后灭屏会不会让 `sleep` 停住。

## 3. 总体架构：测试在手机上自己跑，电脑只负责部署和同步

```
电脑（TestEngineer）                              手机 /data/local/tmp/te/
 DeviceTestDeployer  --推送、启动-->               runner.sh（setsid nohup，父进程为 1）
 DeviceTestSync      <--状态、增量数据--           runs/<id>/state.json, samples.csv ...
 DeviceTestCenter（单例，监听设备连接）            负载进程：device-helper.jar / Monkey / 播放器
 本地存储 <数据目录>\device-tests\<序列号>\<id>\
```

- 电脑端只负责：部署、启动、确认已经跑起来、停止、查询状态和增量拉数据。
- 手机端运行器负责：计时、启动并看护负载、采样、写状态、触发安全保护、到时间收尾、恢复设置、更新通知。
- **线断了不影响手机端。** 电脑端的任何长连接（例如实时刷新）断开后都不能影响测试本身。

### 3.1 手机端目录和文件格式

```
/data/local/tmp/te/
  runner.sh                  运行器，所有测试共用，版本号写在文件头
  watchdog.sh                看门狗，见 3.2 第 8 条
  lib/<测试类型>.sh          各测试项的负载和采样片段，由 runner.sh 引入
  te-device-helper.jar       整机测试专用的副本，带加压命令；内容哈希相同就跳过推送
  runs/<测试ID>/             测试ID = yyyyMMdd-HHmmss-<4位随机>
    plan.json                测试参数：类型、时长、参数、保护阈值、开始时间（epoch 和手机本地时间）、boot_id、原设置
    plan.env                 由电脑生成的 shell 变量版本，runner 直接 source，不需要解析 JSON
    restore.env              原设置的 shell 变量版本，由 runner 启动时写入，看门狗直接 source
    state.json               当前状态，每次采样时原子覆盖（先写 .tmp 再 mv）
    samples.csv              整机采样，只追加
    load.csv                 负载指标（算力分、丢帧、断续等），只追加
    events.log               事件，只追加，每行：uptime毫秒\t类型\t详情
    crash.log                logcat -b crash 落盘，最大 4 MB，超出后滚动
    result.json              收尾时写入
    stop                     电脑写入这个文件表示请求停止
    runner.pid / load.pid / watchdog.pid
                             进程号、启动时间、命令行指纹，停止前用来核对
```

应用页现有的 `/data/local/tmp/te-device-helper.jar`（`DeviceHelperClient.RemoteJarPath`）每次刷新应用列表都会重新推送。整机测试不和它共用同一个文件，否则加压进程运行期间文件可能被覆盖。两处用的是同一个本地 `device-helper.jar`，只是在手机上各放一份。

`state.json` 字段：

| 字段 | 说明 |
|---|---|
| `runId`、`type`、`runnerVersion` | 测试 ID、测试类型、运行器版本 |
| `status` | `starting` / `running` / `finishing` / `completed` / `stopped` / `guard_stopped` / `failed` |
| `startUptimeMs`、`elapsedMs`、`durationMs` | 开始时的开机时长、已运行时长、设定时长 |
| `bootId` | 启动时的 boot_id |
| `heartbeatUptimeMs`、`heartbeatEpoch` | 最后一次心跳 |
| `sampleRows`、`loadRows`、`eventRows` | 各文件已写行数，方便电脑核对 |
| `lastEvent`、`guardReason`、`exitReason` | 最近事件、保护停止原因、结束原因 |

`samples.csv` 的列（文件第一行写列名）：

| 类别 | 列 |
|---|---|
| 时间 | uptime、epoch |
| CPU | `/proc/stat` 的 total 和 idle |
| 内存 | MemTotal、MemAvailable、SwapFree |
| 电池 | 电量、电池温度、是否插电、电压、电流（如果能读到） |
| 温度 | 热状态等级、skin、CPU、GPU 温度 |
| 频率 | 各 policy 的当前频率、上限频率和硬件最高频率。簇的数量因机型而异，所以合并写在一个字段里，例如 `policy0:cur:max:hw;policy6:cur:max:hw` |

和现有 `DeviceSnapshotParser.Script` 的关系：
- 现有脚本输出的是分段文本（用 `@@名称` 行分隔），由电脑端解析，不能直接当 CSV 用。它没有 uptime、SwapFree、电压和电流，却有这台手机读不到的 PSI。
- 手机端在 `lib/common.sh` 里新写一段采样，用 awk 从 `dumpsys battery`、`dumpsys thermalservice` 等输出里取值，每次输出一行 CSV。PSI 不采。
- 电脑端新增「一行 CSV → `DeviceMetricSnapshot`」的解析。`DeviceMetricSnapshot` 在末尾加 SwapFree、电压、电流三个可空字段并给默认值，不影响现有 Monkey 监控。
- 现有的分段解析保留给 Monkey 监控用。两边共用模型和 `MonkeyPerfAnalyzer` 里的计算（CPU 占用率、频率上限占比等）。

### 3.2 运行器（runner.sh）的行为

1. **启动：**
   - source `plan.env`，记录 `boot_id`、`/proc/uptime` 和手机本地时间（`date '+%Y-%m-%d %H:%M:%S'`，收尾时用来过滤 dropbox），写 `runner.pid`。
   - 读取并保存原设置（屏幕超时、亮度和亮度模式、媒体音量、`stay_on_while_plugged_in`），写入 `plan.json` 的 restore 段和 `restore.env`。
   - 启动看门狗（见第 8 条）。
   - 尝试把屏幕超时设为最大值（2147483647），然后立刻读回。读回不是目标值就记一条 `settings_rejected`，同一项后面不再反复写。不修改 `stay_on_while_plugged_in`，不执行 `svc power stayon`。固定亮度同样要读回，自动亮度打开时写不进去。
   - 写 `state=running`，发一次通知。
2. **主循环**（每 `interval` 秒一次，默认 5 秒）：
   - 采一行整机数据，追加到 `samples.csv`。
   - 只复核已经读回成功的防休眠项。没生效的项不要每个周期重写。
   - 调用当前测试项的 `tick` 函数：看护负载、写 `load.csv`、检测事件。
   - 检查安全保护条件、`stop` 文件和截止时间。
   - 原子更新 `state.json`。通知只在开始和结束时各发一次。
3. **计时**：用 `/proc/uptime` 计算，不受修改系统时间影响。手机重启后运行器也就不在了，由电脑端检测到 boot_id 变化并标记。
4. **负载的截止时间**：每个负载进程启动时就带上截止时间参数，并定期检查 `stop` 文件。即使运行器被系统杀掉，负载也会在截止时间自行退出，不会一直烧机。
5. **收尾**（任何退出路径都要走，用 `trap` 处理 EXIT、TERM、INT、HUP）：
   - 停掉负载（核对 `load.pid` 指纹后再 kill）。
   - 恢复原设置。
   - 拷贝 dropbox 中开始时间之后新增的条目列表（`DropBoxParser` 已有解析逻辑）。
   - 写 `result.json`，把 `state.json` 改为最终状态，更新通知为「已完成」。
6. **防重复启动**：同一台手机同一时间只允许一个整机测试，用 `runs/active` 锁文件加 pid 核对实现。前一个测试的进程已经不在时，视为过期锁。
7. **自检**：电脑启动测试后 3 秒内读取 `state.json`，如果状态没有变成 `running`，就把运行器的报错（把 stderr 重定向到 `runs/<id>/runner.err`）显示给用户。
8. **看门狗**（`watchdog.sh`）：运行器启动时另起一个独立的 `setsid` 进程，防止运行器在拔线期间被系统结束后，手机一直亮屏到没电。
   - 每分钟核对一次 `runner.pid` 的指纹，确认运行器还在。
   - 运行器不在、又没有 `result.json` 时：结束残留的负载进程，按 `restore.env` 恢复设置，把 `state.json` 改为 `failed`，`exitReason` 写「运行器异常退出」，更新通知，然后自己退出。
   - 运行器正常收尾后，看门狗随之退出。

### 3.3 拔线后为什么能继续跑
- **防休眠：** 拔线后屏幕熄灭会让手机进入深度休眠，测试也就停了。用户同意测试期间保持亮屏。但这台 vivo 上 shell 改不了屏幕超时，`svc power stayon` 又还不能安全地试，所以拔线后的常亮目前没有落实的办法。运行器仍然尝试修改屏幕超时并读回；不生效时测试可以继续，界面必须说明拔线后可能按原来的超时灭屏。物理拔线的结果出来之前，不要把「可以拔线」写成已经成立。
- **防误关屏：** Monkey 加 `--pct-syskeys 0`，避免随机按到电源键。
- **负载进程的存活：** 用 `setsid` 脱离 adb 会话，进程不会因为 adbd 断开而收到 SIGHUP。vivo 系统是否会清理 shell 后台进程，在第 0 阶段验证。

### 3.4 电脑端：同步和重连
- **DeviceTestCenter（单例服务）：**
  - 订阅现有的设备连接事件（track-devices）。设备一连上，就执行 `ls runs/` 加 `cat runs/*/state.json`。
  - 合并本地存储中的记录，更新测试列表。
- **本地存储：** `<AppPaths.DataDirectory>\device-tests\<序列号>\<测试ID>\`，不要写死路径。安装模式下是 `%LocalAppData%\TestEngineer\TestEngineer\device-tests\`，便携模式下是 `<程序目录>\Data\device-tests\`。存放 `plan.json` 副本、已拉回的文件、`sync.json`（各文件已拉取的字节偏移量）和生成的报告。电脑或软件重启后都能恢复。
- **增量拉取：** 按 `sync.json` 里的偏移量读取新增部分（`tail -c +<偏移量+1> file`）。只接收完整的行，不完整的末行留到下次再拉。
  - 偏移量按手机端的字节数算：拉取命令先取文件大小，只输出到最后一个换行符为止，并把实际输出的字节数一起返回，电脑端用这个数推进偏移量。
  - 不能用电脑端收到的字符串长度来算。`AdbProcessRunner` 会把输出按 UTF-8 解码，遇到中文或坏字节，长度就和手机上的字节数对不上。
- **连接状态下：** 每 5 秒同步一次，实时刷新图表。
- **状态推断：**

| 条件 | 显示 |
|---|---|
| `running`，心跳在 3 个采样周期内 | 运行中（已连接） |
| 设备未连接 | 运行中（未连接，最后心跳 xx 前） |
| `running`，心跳停了超过 3 个采样周期，进程还在 | 疑似卡死，提示用户查看手机 |
| `failed`（由看门狗写入） | 异常退出，设置已由看门狗恢复。用已有数据出报告，并注明 |
| `running`，进程已不在，也没有 `result.json` | 异常退出，看门狗也没有起作用。电脑端补做设置恢复，用已有数据出报告，并注明 |
| 当前 boot_id 和 plan 里的不一致 | 设备中途重启：记为稳定性事件，注明第几分钟中断，并读取 `sys.boot.reason` |
| `completed`、`stopped`、`guard_stopped` | 拉回全部文件，生成报告，弹出会自动消失的提示条 |

- **停止：** 写入 `runs/<id>/stop` 文件，等运行器收尾（最多 20 秒）。超时后核对 pid 指纹再强制结束，然后由电脑端补做设置恢复，原设置来自 `plan.json` 的 restore 段。
- **清理：** 只能由用户手动删除手机上的测试目录。批量删除前要确认，删除已拉回的数据不影响本地报告。

## 4. 通用功能

### 4.1 时长和停止条件
- **时长：** 预设 10、30 分钟，1、2、4、8、12、24 小时，也可以自定义（最少 1 分钟，最多 72 小时）。
- **可选的提前结束条件：** 电量 ≤ X%、出现第一次崩溃或 ANR、设备过热。
- **安全保护（默认开启，阈值可调）：**
  - 电池温度 ≥ 50°C，或热状态 ≥ 4 级（危急）。
  - 电量 ≤ 5%。
  - 可用存储 < 500 MB（存储类测试）。
  - 触发后停止加压，状态记为 `guard_stopped`，原因写入报告。

### 4.2 设置的修改与恢复
| 设置 | 使用场景 | 命令 |
|---|---|---|
| 屏幕超时 | 所有测试 | `settings put system screen_off_timeout`，写完立刻读回。这台 vivo 上读回仍是原值，记 `settings_rejected`，不要反复写 |
| 保持亮屏 | 暂不修改 | 不执行 `svc power stayon`，也不改 `stay_on_while_plugged_in`。原值 15 还没有验证过能改回去 |
| 亮度（可选固定值） | 让功耗数据可比 | `screen_brightness_mode` 和 `screen_brightness`。自动亮度打开时写不进去，同样要读回 |
| 媒体音量 | 音频、视频测试 | `cmd media_session volume --stream 3 --set N`，先 `--get` 读取原值 |
| timestats 开关 | 视频测试；内存压力可选 | 这台手机上 `-dump` 不用先 `-enable` 就有计数，而且读不出原开关。开始和结束各 dump 一次，用增量。不要 `-disable` |
| Wi-Fi / 蓝牙开关 | 第二批无线测试 | `svc wifi`、`cmd bluetooth_manager` |
| 电池统计重置 | 第二批待机功耗 | `dumpsys batterystats --reset`，无法恢复，需要在界面上说明 |

### 4.3 手机通知
- 用 `cmd notification post -S bigtext -t "TestEngineer" te_test "<类型> · <状态>"`。正文写在最后的位置参数里；这台手机上 `bigText` 是空的。
- 开始和结束各发一次。这条通道会出声，不要周期刷新。
- 没有取消命令。页面上说明结束后需要手动划掉这条通知。

### 4.4 报告（所有测试项共用）
- **结构：**
  1. 测试信息：设备型号、系统版本、build 指纹、测试类型和参数、开始和结束时间、实际时长、是否在拔线状态下运行（由采样中的插电状态推断）。
  2. 核心指标表：每个测试项各自的关键数字。
  3. 观察提示：只描述现象，例如「性能保持率 62%，后期明显降频」，不判通过或不通过。提示线在设置里可以改。
  4. 事件时间线。
  5. 趋势图：所有图共用一条时间轴，图表规则和现有 `TrendChart` 一致（每图一条 Y 轴、系列顺序固定、悬停提示）。
  6. 原始数据说明。
- **导出：**
  - **HTML**：单个文件，内联 SVG 图表和数据，不依赖外部资源，双击就能用浏览器打开。
  - TXT 和 CSV：沿用 `MonkeyPerfAnalyzer.FormatReport` 和 `FormatCsv` 的风格。
  - 原始数据压缩包：手机端测试目录的全部文件。
- **基线对比**：选择同类型的两份报告，逐项列出两者的数值、差值和变化百分比，图表叠加两条曲线（按相对时间对齐）。

## 5. 第一批测试项

### 5.1 CPU 压力
- **参数：**
  - 线程数：默认等于核数，也可以手动指定。
  - 负载比例：100%、75%、50%。用占空比实现，每 100 毫秒为一个周期。
- **加压：** device-helper 增加 `stress-cpu --threads N --duty P --deadline <uptimeMs> --stop <stop 文件路径> --out <load.csv>` 命令。
  - 每个线程交替执行固定的整数和浮点运算（例如 LCG 加 sqrt、乘加循环），避免被编译器优化掉。
  - 每 10 秒输出一行：uptime 和完成的总循环数（算力分）。
- **采样：** 通用整机采样，加上每 10 秒一次各 policy 频率（已包含在 samples 里）。
- **指标：**
  - **性能保持率** = 最后 5 分钟（时长较短时取最后 20%）的平均算力分 ÷ 前 1 分钟的平均算力分。
  - 最高温度和温升速度。
  - 各簇频率上限首次被压低的时间点和压低幅度（复用 `CpuPolicyFreq.CapRatio`）。
  - 各热状态等级的持续时间。
  - 每小时掉电量，只在拔线时计算。
- **图表：** 算力分、各类温度、各簇频率上限占比、热状态、电量。

### 5.2 视频播放
- **参数：**
  - 视频文件：电脑上的文件或手机上已有的文件。
  - 播放器：默认交给系统处理，也可以从已安装应用里选。
  - 媒体音量；是否固定亮度。
- **文件准备：**
  - 电脑文件：推送到 `/sdcard/Download/TestEngineer/`，比较远端大小确认推送完整。
  - 推送后用 `am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d file://...` 触发扫描，Android 16 上如果无效就用 `content call` 或 `cmd media`。
  - 用 `content query --uri content://media/external/video/media --where "_data='...'"` 查到 `_id`，拼成 `content://` 地址。查不到时退回 `file://` 地址并记录警告。
- **播放与看护：**
  - 用 `am start -a android.intent.action.VIEW -d <uri> -t video/* [-n <组件>]` 打开。
  - 每次 tick 检查前台 Activity（`dumpsys activity activities | grep -m1 topResumedActivity`）和播放状态（`dumpsys media_session` 中的 state=3 表示正在播放）。
  - 不在播放、或前台不是播放器时，重新打开。重新打开前先判断是播完了还是中断了：
    - 媒体时长在查 `_id` 时从媒体库的 `duration` 列一并取出。播放位置取 `dumpsys media_session` 里播放状态的 `position`，并按其中的更新时间和播放速度推算到当前。
    - 最后一次看到的播放位置距离结尾不到两个采样周期，算**播完**：在 `events.log` 中记一次「循环」，不计入中断。
    - 其他情况算**中断**：记录一次中断，以及恢复所用的时间。
    - 取不到时长或播放位置时无法区分，统一记为「重新打开（原因未知）」，报告中注明。
  - 如果播放器支持循环模式，用户可以自行开启，这时不会产生重新打开的记录。
- **指标：**
  - 开始时启用 timestats，每分钟 dump 一次，算出 `missedFrames` 增量和总帧数增量，得到丢帧率。结束时按 4.2 的规则处理开关状态。整机统计，已获用户认可。
  - logcat 中的 MediaCodec、ACodec、CCodec 报错计数，用 `logcat -b main` 加过滤，结果写入 `events.log`。
  - 循环次数、中断次数、原因未知的重新打开次数、平均恢复时间。
  - 温度、各簇 CPU 频率、GPU 频率（读 `/sys/class/kgsl/kgsl-3d0/devfreq/cur_freq` 或 `/sys/class/devfreq/*gpu*/cur_freq`，读不到就不显示）、每小时掉电。

### 5.3 音频播放
- **参数：** 音频文件、播放器、媒体音量。
- **准备和看护：** 和视频相同（包括播完和中断的区分），MIME 类型改为 `audio/*`，媒体库地址改为 `audio/media`。
- **指标：**
  - 每次 tick 解析 `dumpsys media.audio_flinger` 中输出线程的 `underruns`、`writeErrors`、`Total writes`，以及混音器的 `partial`、`empty` 计数，计算增量。
  - 线程或 Track 重建会导致计数归零，检测到计数变小时按归零处理并记录。
  - 播放中断次数、温度、每小时掉电。
- **注意：** audio_flinger 是系统的输出线程，播放器以外的声音也会计入。报告里要注明这一点。

### 5.4 整机稳定性
- **模式 A，全系统 Monkey：**
  - 参数：事件间隔（默认 300 毫秒）、各类事件比例（触摸、手势、应用切换等）、seed。
  - 命令：`monkey --throttle T --pct-syskeys 0 --ignore-crashes --ignore-timeouts --ignore-security-exceptions -v -v <很大的次数>`，由运行器在截止时间结束它。**不加 `--monitor-native-crashes`。**
  - Monkey 意外退出时重新启动，并记录一次事件。
  - **防护：** 全系统 Monkey 会随机点进任何界面，可能改掉屏幕超时、打开飞行模式、关掉 USB 调试、拨出电话或发出短信。
    - 默认带包黑名单（`--pkg-blacklist-file`，文件放在测试目录）：设置、电话、短信、应用安装器。默认项按 Intent 和角色解析得到（例如 `cmd role get-role-holders`），不写死包名；用户可以增减。
    - 黑名单挡不住下拉状态栏里的快捷开关，所以运行器复核已经生效的防休眠设置（见 3.2）。这台 vivo 上屏幕超时写不进去，复核也不能把这项补上。
    - 开始前用确认框说明这些副作用，建议使用没有登录账号、没有插 SIM 卡的测试机。
- **模式 B，多应用轮流：**
  - 参数：应用清单（从已安装应用中勾选，可以保存为预设）、每个应用的停留时间（默认 3 分钟）、每个应用内的 Monkey 事件间隔。
  - 运行器按顺序循环清单中的每个应用：
    1. `am force-stop`。
    2. `am start -W -n <启动 Activity>`，记录 TotalTime 和 WaitTime 作为冷启动耗时。启动 Activity 用 `cmd package resolve-activity --brief`。
    3. 对这个应用跑 `monkey -p <包名>`，直到停留时间结束。
    4. 换下一个应用。
- **指标：**
  - `logcat -b crash` 落盘，统计各进程的 Java 崩溃和 Native 崩溃。
  - ANR：从 dropbox 的 `data_app_anr`、`system_app_anr` 等条目统计。
  - 收尾时对比 dropbox 新增条目，复用 `DropBoxParser.StabilityTags`，涵盖 SYSTEM_TOMBSTONE、system_server 崩溃、看门狗、系统重启、内核异常等。
  - `dumpsys activity exit-info <包名>`：每个包被系统杀掉的次数和原因（模式 B）。
  - 每个应用冷启动耗时的趋势，用 `MonkeyPerfAnalyzer.Trend` 做最小二乘拟合，判断是否越用越慢。
  - 手机重启：boot_id 变化。
- **报告：** 按应用列出崩溃、ANR、被杀次数和启动耗时（首次、中位数、最后一次），事件时间线，整机温度和内存曲线。

## 6. 第二批测试项

第二批与第一批共用运行器、同步、报告框架，每项只新增负载、采样片段和分析器。

### 6.1 内存压力
- **参数：**
  - 模式：
    - 保持：占用指定比例并一直保持。
    - 锯齿：占用、释放、再占用，循环往复。
    - 阶梯：每 N 分钟增加 10%，直到被系统杀掉或达到上限，用来找出系统能承受的程度。
  - 目标：可用内存的百分比（默认 70%）或固定 MB 数。
- **加压：** device-helper 增加 `stress-mem --mode hold|saw|step --target ... --deadline ... --stop ... --out ...` 命令。
  - 用 `ByteBuffer.allocateDirect` 分块（每块 64 MB）申请，每 4 KB 写一次，确保真正占用物理内存。直接内存不受 Java 堆上限限制。
  - 保持阶段每 30 秒把已申请的页重新访问一遍，防止被换出到交换分区后失去压力。
  - `load.csv` 记录已申请的大小，以及每次申请失败或被拒的情况。
- **加压进程的回收优先级：** 已确认 shell 启动的进程 `oom_score_adj` 是 -1000。不调整的话，低内存回收机制（lmkd）不会杀加压进程，只会杀别的进程，阶梯模式可能一直压到系统进程被杀、手机重启。
  - 加压进程启动后把自己的 `oom_score_adj` 调高。默认值暂定 800：比缓存进程（900–999）低，所以后台应用先被回收；比前台应用和系统进程高，所以轮到它们之前加压进程先被回收。能否调高、具体取多少，在第 0 阶段实测后确定。
  - 第二道保护：`MemAvailable` 低于下限时，加压进程立即释放一部分内存并记录事件；连续多次触发则按安全保护停止，状态记为 `guard_stopped`。下限的默认值在第 0 阶段确定。
  - 运行器和看门狗不调整，保持 -1000。
- **自身被杀的处理：** 运行器发现加压进程不在时，记录「加压进程被系统回收（时间、当时的占用量）」，按模式决定是否重新启动。
- **指标：**
  - 后台应用被杀的数量和名单：每次 tick 用 `dumpsys activity lru` 或 `ps -A -o NAME,ADJ` 对比缓存进程列表的变化，结合 logcat 中 lmkd 的 `Kill '...'` 行。
  - 可用内存、交换分区、zram 使用量的曲线（`/proc/meminfo`，可选读 `/sys/block/zram0/mm_stat`）。
  - `/proc/vmstat` 中 `pgmajfault`、`pswpin`、`pswpout` 的增量。
  - 前台卡顿：可选同时开启 timestats，统计丢帧。
  - 阶梯模式额外给出「首次出现被杀时的占用量」。
- **交互：** 开始前用确认框提示：会关闭后台应用、可能导致未保存的内容丢失。

### 6.2 存储读写
- **参数：**
  - 模式：
    - 跑分：顺序写、顺序读、随机 4K 读写，各跑一轮，适合短时间。
    - 耐久：在时长内循环「写入、校验、删除」，检查数据是否损坏，观察速度是否随时间下降。
  - 测试文件大小：默认 1 GB，跑分模式可选 2–4 GB；使用前检查可用空间，至少保留 1 GB。
  - 位置：`/sdcard/Download/TestEngineer/io/`。
- **实现：** device-helper 增加 `stress-io` 命令。
  - 顺序写：用 `FileOutputStream` 写 4 MB 块，结束时 `FileDescriptor.sync()`，计时包含同步时间。
  - 顺序读：读取前文件可能已在页缓存中（没有 root 无法清缓存）。缓解办法：读取的文件大小要大于等于可用内存的 1.5 倍；空间不足时，在报告中注明「读速度可能受缓存影响」。
  - 随机 4K：用 `RandomAccessFile` 随机偏移读写，统计 IOPS。
  - 耐久模式：写入内容带上块号和 CRC32，读回校验，出错时记录偏移量。
  - 每轮结果写入 `load.csv`。
- **指标：** 各模式的 MB/s 和 IOPS（每轮一行），速度随时间的趋势，校验错误数，存储温度（如果 thermalservice 里有），剩余空间。
- **收尾：** 删除测试文件，即使异常退出也要删。电脑端同步时如果发现残留文件，提示用户清理。

### 6.3 亮灭屏循环
- **参数：** 循环次数或时长，亮屏保持时间（默认 5 秒），灭屏时间（默认 5 秒）。
- **实现：**
  - 灭屏用 `input keyevent KEYCODE_SLEEP`（223），亮屏用 `input keyevent KEYCODE_WAKEUP`（224）。
  - 亮屏耗时：发送唤醒键后轮询 `dumpsys power | grep mWakefulness`（或读 `Display Power: state=ON`），记录从发键到状态变为 Awake 的时间。也可以对照 logcat 中 `Screen turning on` 等行的时间戳。
  - 解锁：本测试要求手机没有设置锁屏密码，开始前检查 `locksettings get-disabled` 和 `dumpsys trust`，有密码时拒绝启动并说明原因；亮屏后用 `wm dismiss-keyguard` 解除锁屏。
- **风险（第 0 阶段验证）：**
  - 灭屏期间，拔线状态下手机可能进入休眠，`sleep` 不会按时醒来，后续亮屏就会延迟。
  - 灭屏时间短（5 秒以内）时一般还来不及休眠。
  - 如果确认会休眠，本测试在界面上标注「需要保持 USB 连接」；或者把灭屏时间限制在已验证不会休眠的范围内，超出时给出提示。
- **指标：** 每轮唤醒是否成功、唤醒耗时的分布（中位数、P90、最大值），失败轮次和对应时间，过程中出现的崩溃或 ANR。

### 6.4 录音（本期不做）
- **结论：** 用户 2026-12-09 决定本期不做，后续考虑和手机端 APK 一起做。
- **原因：**
  - 原方案是复用驱动分析模块的录音路径（`DriverAnalysisService` 中的 `tinymix` 通路设置加 `tinycap`）。
  - 在 V2531A（user 固件）上，`/dev/snd/*` 属于 `system:audio`，权限 0660，shell 用户不在 `audio` 组，`tinymix` 报 `Failed to open mixer`，录音设备打不开。这和是否拔线无关。
  - 原计划的备选 `cmd media.audio_policy` 不能录音。
- **留给以后的设计**：
  - 参数：时长、分段长度（默认每段 60 秒）、采样率和声道。分段文件只保留最近 N 段，避免占满存储。
  - 分析在电脑端对拉回的 WAV 进行：
    - 静音段：RMS 低于阈值且持续超过 X 毫秒。
    - 削波和爆音：样本达到满幅，或相邻样本突变。
    - 断续：数据长度少于预期时长。
  - 指标：每段的 RMS、峰值、静音段、削波次数，以及录制失败次数。

### 6.5 录像（相机）
- **参数：** 时长、分段长度（默认每段 5 分钟）、相机应用（默认系统相机）。
- **实现：**
  - 用 `am start -a android.media.action.VIDEO_CAMERA` 打开相机的录像模式。
  - 开始和停止录制：发送 `input keyevent KEYCODE_CAMERA`（27）。部分机型不支持时，改为让用户在测试前手动点一次录制按钮，由工具记录按钮坐标，之后用 `input tap` 模拟点击。
  - 通过检查 DCIM 目录下最新的视频文件，确认文件在生成且大小在增长。
  - 每个分段结束时停止、再开始，产生新文件；只保留最近 N 个文件，旧文件删除前先记录大小和时长。
- **指标：**
  - 分段成功率、文件大小增长速度（对应码率是否稳定）。
  - 每个文件的时长：用 `ffprobe` 在电脑端分析抽样文件，如果没有附带 ffprobe，就只看文件大小。
  - 相机服务报错：logcat 中 `CameraService`、`Camera3-` 的 E 级别日志。
  - 相机进程崩溃、温度、因过热被相机应用主动关闭的次数（从 logcat 关键字识别）。
- **风险：** 各厂商相机的交互差异很大。第 0 阶段先在 V2531A 上验证，界面上标注「实验性」。

### 6.6 Wi-Fi / 蓝牙开关循环与网络稳定性
- **参数：** 开关对象（Wi-Fi、蓝牙或两者）、循环间隔、可选 ping 目标（默认网关）。
- **实现：**
  - `svc wifi disable/enable`，`cmd bluetooth_manager disable/enable`。
  - Wi-Fi 重连耗时：开启后轮询 `cmd wifi status`，直到变为已连接；再执行 `ping -c 1 -W 1 <网关>` 确认网络可用。网关从 `ip route` 获取。
  - 蓝牙开启耗时：轮询 `dumpsys bluetooth_manager | grep -m1 state`。
  - 网络稳定性：每次 tick 执行 `ping -c 3`，记录丢包率和延迟。
- **注意：** 如果 adb 是通过 Wi-Fi 连接的，关闭 Wi-Fi 会断开连接。这正好依赖本模块的断线续跑能力，但开始前要提示用户。
- **指标：** 每轮是否成功和重连耗时的分布，失败轮次，ping 的丢包率和延迟曲线。

### 6.7 重启循环（必须保持 USB 连接）
- 手机重启后运行器也会结束，所以本测试由电脑端驱动，界面上明确标注「需要保持连接」。
- **流程**（每轮）：
  1. 执行 `adb reboot`，记录时间。
  2. `adb wait-for-device`。
  3. 轮询 `getprop sys.boot_completed`，直到变为 1。
  4. 记录开机耗时，读取 `sys.boot.reason`、`ro.boot.bootreason`，以及 `dmesg` 中首次出现的时间戳等。
  5. 等待 N 秒后进入下一轮。
- **失败判定：** 超过时限（默认 3 分钟）设备仍未出现或没有开机完成，记为失败并停止，提示用户检查手机。
- **指标：** 开机耗时的分布、失败轮次、异常重启原因、每轮开机后 dropbox 中的新增条目。
- **实现位置：** 电脑端的 `RebootCycleRunner`，不使用手机端运行器，报告框架共用。

### 6.8 待机功耗
- **参数：** 时长。测试期间需要拔线、灭屏，用户重新连上后结束测试。
- **实现：**
  - 开始时记录电量、电池电压、时间和 `boot_id`，执行 `dumpsys batterystats --reset`（需要提示用户这会清空电池统计）。
  - 灭屏后运行器不做采样，保持空闲，避免影响功耗。
  - 用户重新连接后，电脑端读取电量差、`dumpsys batterystats`（唤醒锁排行、唤醒原因、各应用耗电估算）和 `dumpsys deviceidle`（是否进入了 Doze）。
- **指标：** 每小时掉电（百分比和估算毫安时）、唤醒锁占用时间最长的前 10 项、内核唤醒原因前 10 项、进入 Doze 的时长占比。
- **说明：** 本测试与「保持亮屏」相反，是唯一不需要保持亮屏的测试。

### 6.9 组合测试和测试队列
- **组合测试：** 同时运行多个负载，例如 CPU 压力 + 视频播放，或内存压力 + 多应用轮流，模拟大型游戏这类重度场景。负载各自写 `load.csv` 的不同列，报告合并显示。
- **测试队列：** 依次执行多个测试，例如「CPU 30 分钟 → 冷却 10 分钟 → 视频 1 小时」。冷却阶段只采样，不加压。由手机端运行器按顺序执行，整个队列也能脱机运行。
- **限制：** 无法在没有 APK 的情况下单独对 GPU 施加压力。视频解码和界面绘制会带来一部分 GPU 负载，报告中如实说明。

## 7. 界面设计（「整机测试」页面）

在左侧导航中新增一级入口「整机测试」，位置放在「调试指令」之后。`Ctrl+1` 到 `Ctrl+9` 已经被现有 9 个页面占用，对应关系不改，新页面用 `Ctrl+0`，同时在命令面板（`MainViewModel.BuildPaletteCommands`）里加入口。页面分三块：

1. **新建测试**（左栏或顶部卡片）：
   - 测试类型卡片：第一批 4 项；第二批上线后加入，实验性的项带标签。
   - 参数表单：时长、提前结束条件、安全保护（默认折叠）、各测试项特有的参数。
   - 文件选择：电脑上的文件用系统文件对话框，手机上的文件用简单的远端文件选择器，可以复用文件页的浏览组件。
   - 「开始」按钮。部署进度显示在顶部任务中心（`TaskCenter`）里。成功后页内显示「已在手机上独立运行，可以拔线」。
2. **测试列表**：每行显示设备、类型、状态标签、进度条、已运行和剩余时间、最后心跳。操作包括查看、停止、取回、删除。设备未连接时停止按钮不可用，并说明原因。
3. **详情和报告**：
   - 运行中：实时图表和事件时间线，最近的事件在最上面。
   - 已完成：显示报告内容，提供导出（HTML、TXT、CSV、原始数据压缩包）、复制摘要，以及「对比…」按钮，用于选择另一份报告做基线对比。

现有调试指令页的「Monkey + 性能监控」保持不变。在它的面板里加一行提示，引导用户使用整机稳定性测试。

## 8. 代码结构

| 项目 | 新增或修改 |
|---|---|
| `TestEngineer.Core/Models/DeviceTestModels.cs` | `DeviceTestType` 枚举；`DeviceTestPlan` 及各测试项的参数 record；`GuardOptions`；`DeviceTestState`；`DeviceTestStatus`；`DeviceTestEvent`；`DeviceTestResult`；`DeviceTestReport`；`ReportComparison` |
| `TestEngineer.Core/Models/MonkeyPerfModels.cs` | `DeviceMetricSnapshot` 在末尾加 SwapFree、电压、电流三个可空字段，带默认值 |
| `TestEngineer.Core/Abstractions` | `IDeviceTestDeployer`、`IDeviceTestSync`、`IDeviceTestStore`、`IDeviceTestAnalyzer`（每种测试一个实现） |
| `TestEngineer.Adb/DeviceTests/Scripts/*.sh` | 内嵌资源：`runner.sh`、`watchdog.sh`、`lib/common.sh`（采样、通知、设置恢复）、`lib/cpu.sh`、`video.sh`、`audio.sh`、`stability.sh`；第二批再加 `mem.sh`、`io.sh`、`screen.sh`、`camera.sh`、`radio.sh`、`standby.sh`。推送前统一去掉 `\r` |
| `.editorconfig`、`.gitattributes` | 加 `[*.sh] end_of_line = lf` 和 `*.sh text eol=lf`，保证脚本在仓库和工作区里都是 LF |
| `TestEngineer.Adb/DeviceTests/DeviceTestScriptBuilder.cs` | 根据测试计划生成 `plan.env`（要做好 shell 转义）、Monkey 黑名单文件，以及要推送的文件列表 |
| `TestEngineer.Adb/DeviceTests/DeviceTestDeployer.cs` | 推送（运行器版本相同就跳过，jar 按内容哈希判断）、启动、自检、停止 |
| `TestEngineer.Adb/DeviceTests/DeviceTestSync.cs` | 列出测试、读状态、增量拉取、检测重启、拉回全部文件 |
| `TestEngineer.Adb/DeviceTests/Parsing/*.cs` | `state.json`、`samples.csv`、`load.csv`、`events.log` 的解析；audio_flinger 计数、timestats、`am start -W`、exit-info、lmkd 日志行、`dumpsys power` 的解析 |
| `TestEngineer.Adb/DeviceTests/Analyzers/*.cs` | 各测试项的分析器，复用 `MonkeyPerfAnalyzer` 中的趋势、格式化、温度和降频判断，必要时把共用部分提取成 `PerfAnalysisCommon` |
| `TestEngineer.Adb/DeviceTests/RebootCycleRunner.cs` | 第二批：电脑端驱动的重启循环 |
| `TestEngineer.Adb/DeviceTests/HtmlReportWriter.cs` | 单文件 HTML，图表用内联 SVG，样式参照 `DESIGN.md` 的颜色变量 |
| `tools/device-helper/src/.../StressCpu.java`、`StressMem.java`、`StressIo.java` | 加压命令，通过入口参数分发；用 `tools/device-helper/build.ps1` 重新构建 `device-helper.jar` |
| `TestEngineer.Desktop/Services/DeviceTestCenter.cs` | 单例：监听设备连接、定时同步、维护测试列表、生成报告并发出提示条 |
| `TestEngineer.Desktop/Services/DeviceTestStore.cs` | 本地存储，根目录取 `AppPaths.DataDirectory` |
| `TestEngineer.Desktop/ViewModels/DeviceTestPageViewModel.cs` 等 | 页面、新建表单、测试列表行、详情和报告 |
| `TestEngineer.Desktop/Views/DeviceTestPage.xaml` | 页面，图表复用 `Controls/TrendChart` |
| `MainWindow.xaml`、`MainViewModel.cs`、导航相关文件、`App.xaml.cs` | 导航入口、`Ctrl+0` 快捷键、命令面板入口和依赖注入注册 |
| `Localization/en.json` | 所有新增文字的英文 |

**测试**（放在 `tests/TestEngineer.Adb.Tests/DeviceTests/`）：
- 脚本生成：`plan.env` 的快照测试，包括带空格、引号和中文的文件路径；Monkey 黑名单文件的生成。
- 运行器和看门狗脚本：用 `sh -n` 做语法检查（Windows 上可以用测试中的 Git Bash，没有就跳过）。
- 所有内嵌脚本不含 `\r`。这一条不依赖 Git Bash，必须跑。
- 各解析器使用真机输出作为夹具，文件放在 `tests/Fixtures/V2531A-devtest-*.txt`。
- 增量拉取：偏移量推进、不完整的末行、文件被截断时的处理、内容里有中文和坏字节时偏移量不错位。
- 状态推断：用表格驱动的方式覆盖第 3.4 节的每一种情况。
- 各测试项分析器（构造数据）：性能保持率、计数归零的处理、播完和中断的区分、冷启动趋势、阶梯模式的首次被杀点等。
- 部署、停止、重连流程：用 `FakeAdbRunner` 测试，模式参照现有 `MonkeyPerfTests` 中的会话测试。

## 9. 分阶段计划

| 阶段 | 内容 | 验收标准 | 预估 |
|---|---|---|---|
| **0 技术验证** | 写一个最小运行器原型（采样加状态文件，不加压），请用户配合实际拔线测试：跑 10 分钟，中途拔线 5 分钟再插上。其余验证项见表格下方的清单 | 在 `docs/device-test-validation.md` 中逐项写出结论；如果出现无法绕过的问题，标注受影响的测试项和替代方案 | 1 天 |
| **1 框架** | 运行器、看门狗、`plan.env`、状态文件、部署、停止、同步、重连、本地存储、安全保护、设置恢复、通知、页面骨架和测试列表、通用采样图表、HTML 报告框架、脚本 LF 换行的保证 | 能跑一个「仅采样」的测试，完整走通拔线、重连、拉回数据、生成报告；停止后设置全部恢复；手动 `kill -9` 运行器后，看门狗能恢复设置 | 2.5–3.5 天 |
| **2 第一批测试** | CPU 压力（含 device-helper `stress-cpu`）、整机稳定性（模式 A 和 B）、视频播放、音频播放，以及各自的分析器和报告 | 4 项各跑一次 10 分钟测试，其中至少一项全程拔线，报告内容正确；视频和音频报告里播完和中断分开计数；全系统 Monkey 跑完后防休眠设置没有被改掉 | 4–5 天 |
| **3 报告增强** | 基线对比、原始数据压缩包导出、提示线可在设置中修改 | 选两份 CPU 报告能正确对比 | 1–1.5 天 |
| **4 第二批 A** | 内存压力、存储读写、亮灭屏循环、Wi-Fi/蓝牙开关循环 | 各跑一次；内存压力要验证后台应用被杀名单的准确性；存储读写结束后测试文件已清理 | 3–4 天 |
| **5 第二批 B** | 重启循环、待机功耗 | 重启循环跑 5 轮，开机耗时与手动测量的误差在 2 秒以内；待机测试 1 小时，重连后能出报告 | 1.5–2 天 |
| **6 第二批 C** | 录像（实验性）、组合测试、测试队列 | 在 V2531A 上能完成 30 分钟录像并正常分段；一个三段的队列能脱机跑完 | 2–3 天 |

**第 0 阶段的验证清单**（除拔线测试外）：

- 断线续跑：
  - 拔线亮屏时是否会休眠。
  - vivo 是否会清理 shell 后台进程。
  - 通知能否显示。
  - device-helper 加压进程在拔线后是否存活。
  - 运行器被 `kill -9` 后，看门狗能否恢复设置。
- 视频和音频：
  - 视频能否循环播放。
  - timestats 的数值是否合理，原开关状态怎么读。
  - audio_flinger 计数是否稳定。
  - 媒体库能否查到 `duration`，`dumpsys media_session` 的播放位置是否可信。
- 稳定性：Monkey 黑名单的默认项（设置、电话、短信、安装器）能否按 Intent 和角色解析出来。
- 内存压力：
  - 加压进程能否把自己的 `oom_score_adj` 调高。
  - 调高后 lmkd 是否先回收缓存进程。
  - `MemAvailable` 下限取多少合适。
- 亮灭屏：灭屏 5 秒和 30 秒后 `sleep` 是否按时醒来。
- 录像：相机能否用按键开始录制。

已经在 2026-12-09 的核对中得到结论、不用再验证的两项：shell 进程的 `oom_score_adj`（-1000），以及 shell 用户能否打开录音设备（不能，录音测试本期不做）。

阶段 4、5、6 之间没有依赖，可以根据需要调整顺序。每个阶段完成后：构建 0 警告，测试通过，真机验证一遍，并更新本文档顶部的状态行。各阶段完成后不加版本号、不打包；到最终版本时，按第 0 节的约定加一次版本号（`Directory.Build.props` 和 `installer/TestEngineer.iss` 一起改）并打包一次。

## 10. 风险

| 风险 | 影响 | 应对 |
|---|---|---|
| 拔线后 vivo 系统清理 shell 后台进程 | 断线续跑失效 | 第 0 阶段验证。用户已决定暂不做 APK；如果确实无法绕过，再和用户讨论 |
| 灭屏后手机休眠 | 亮灭屏循环、待机测试的时间不准 | 亮灭屏限制灭屏时长或要求保持连接；待机测试本来就不需要采样 |
| 加压进程默认不会被 lmkd 回收（`oom_score_adj` 为 -1000） | 内存压力把系统进程压垮，手机重启 | 加压进程调高自己的 `oom_score_adj`，再加 `MemAvailable` 下限保护 |
| 调高之后加压进程被 lmkd 回收 | 内存压力无法持续 | 自动重新启动并记录；阶梯模式把被杀当作测试结果之一 |
| 全系统 Monkey 改掉系统设置，或拨出电话、发出短信 | 拔线后手机休眠，测试停掉；产生费用或误操作 | 默认包黑名单；每次 tick 复核防休眠设置；开始前用确认框说明，建议用测试机 |
| 视频、音频自然播完被当成中断 | 中断次数虚高 | 用媒体时长和播放位置区分；取不到时单独归类并在报告中注明 |
| 手机端脚本带 `\r` | 运行器在手机上启动失败 | `.editorconfig` 和 `.gitattributes` 固定 LF；推送前去掉 `\r`；加测试 |
| 录音设备 shell 用户打不开 | 录音测试无法实现 | 本期不做，后续考虑和手机端 APK 一起做 |
| 各厂商播放器和相机行为不一致 | 视频、音频、录像的看护逻辑失效 | 允许用户指定播放器；录像标注为实验性；所有中断都记录下来，而不是让测试失败 |
| timestats 只能统计整机 | 丢帧率混入其他界面的数据 | 用户已接受；报告中注明 |
| audio_flinger 计数会归零 | 增量计算错误 | 检测到计数变小时按归零处理 |
| 测试结束后设置没有恢复（运行器异常退出） | 手机一直亮屏 | 手机端看门狗发现运行器不在就恢复设置；看门狗也失效时，电脑端同步时按 `plan.json` 的 restore 段补做恢复，并在界面上提示 |
| 存储测试占满空间 | 影响手机使用 | 开始前检查空间并设置下限，安全保护会在可用空间不足时停止，收尾时删除文件 |
