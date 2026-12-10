# device-agent（TestEngineer Agent）

手机端测试 APK，开发计划见 `docs/device-agent-apk-plan.md`。负责加压、测量和人工引导；计时、设置恢复、看门狗由电脑端和运行器负责。
编译好的 `te-agent.apk` 提交到仓库，日常开发 TestEngineer 不需要 Android 构建环境；只有改了 APK 源码才需要重新构建。

- 包名：`com.testengineer.agent`，minSdk 26，targetSdk 36
- Kotlin + 普通 View，依赖只有 AndroidX Core 和 Media3 ExoPlayer
- 不依赖 Google Play 服务，不联网上报任何数据（只有 Wi-Fi 吞吐量测试会访问用户指定的地址或局域网里的电脑）

## 构建

```powershell
pwsh -File tools/device-agent/build.ps1            # release，固定签名，产物 te-agent.apk
pwsh -File tools/device-agent/build.ps1 -Debug     # 调试签名，产物 te-agent-debug.apk
```

需要 JDK 17+、Android SDK（platforms;android-36、build-tools）。第一次构建要联网下载 Gradle 和依赖。
签名配置见 `signing/README.md`。`build.ps1` 会先跑单元测试（`gradlew testDebugUnitTest`）和 lint，`-SkipTests` 跳过。

## 安装

```powershell
adb install -r -g te-agent.apk
adb shell pm grant com.testengineer.agent android.permission.ACCESS_BACKGROUND_LOCATION
adb shell dumpsys deviceidle whitelist +com.testengineer.agent
adb shell cmd appops set com.testengineer.agent RUN_ANY_IN_BACKGROUND allow
adb shell cmd appops set com.testengineer.agent RUN_IN_BACKGROUND allow
```

## 控制协议（协议版本 1）

启动（LaunchActivity 和 CommandReceiver 要求调用方持有 `android.permission.DUMP`，adb shell 有，普通应用没有）：

```text
am start -n com.testengineer.agent/.LaunchActivity \
  --es run_id <测试ID> --es module <模块> --es plan_b64 <参数 JSON 的 Base64> \
  --el deadline_elapsed_ms <截止时间，elapsedRealtime 毫秒，0 = 无> --es lang zh|en
```

运行中的命令：

```text
am broadcast -n com.testengineer.agent/.CommandReceiver -a com.testengineer.agent.CMD --es run_id <id> --es cmd stop|next|skip|redo|abort
```

停止的三道保险：广播 `stop`；在数据目录写 `stop` 文件（shell 可写）；20 秒内没有 `agent-result.json` 就 `am force-stop com.testengineer.agent`。
APK 自己也会在截止时间到达时收尾，不依赖运行器。

### 数据目录

`/sdcard/Android/media/com.testengineer.agent/runs/<run_id>/`（shell 可读写）：

| 文件 | 内容 |
|---|---|
| `agent-state.json` | 每秒原子覆盖：protocolVersion、agentVersion、runId、module、status（starting/running/guiding/finishing/completed/stopped/failed）、phase、stepId/stepIndex/stepCount/stepTitle/stepStatus/stepRemainingMs、heartbeatElapsedMs、heartbeatUptimeMs（应用读不到 /proc/uptime 时为 -1）、counters、lastError |
| `agent-load.csv` | 每秒一行，第一行是列名，列由模块决定 |
| `agent-events.log` | `elapsedMs\t类型\t详情` |
| `agent-result.json` | 收尾时写：status、reason（deadline/stop_command/stop_file/abort/done/error/superseded）、counters、summary |
| `steps.json` | 引导式测试每一步的结果：outcome（completed/skipped/timeout）、用时、重做和被碰到次数、note、measurements |
| `plan.json` | 本次收到的参数 |

时间都是 `SystemClock.elapsedRealtime()`（开机以来，含休眠），和 shell 的 `/proc/uptime` 同一时间轴。

### 模块和参数

| module | 界面 | 主要参数（plan JSON） | 专用文件 |
|---|---|---|---|
| `idle` | 否 | — | — |
| `gpu` | 屏上渲染时是 | `level`=low/medium/high，`loops`、`layers`（自定义），`offscreen`，`scale`，`width`/`height`（离屏） | — |
| `video` | 是 | `files`[]，`streams`（1–4），`force_sw`，`volume` | — |
| `audio` | 否 | `files`[]（为空时播放正弦波），`output`=default/speaker/headset，`volume` | — |
| `record` | loopback 时是 | `mode`=long/loopback，`source`=mic/camcorder/voice_recognition/unprocessed，`rate`，`channels`，`save`，`segment_s`，`keep`，`silence_db`，`silence_ms`；回环另有 `volume_pct`（60，程序能改音量时才生效）、`min_snr_db`（10） | `rec/audio-*.wav`，`rec/loopback-*.wav` |
| `camcorder` | 否 | `camera_id`，`width`，`height`，`fps`，`codec`=h264/hevc，`bitrate`，`segment_s`，`keep`，`audio` | `rec/video-*.mp4`，`rec/segments.csv`，`cameras.json` |
| `memory` | 否 | `mode`=app/gl，`target_mb`，`step_mb`，`step_interval_ms`，`java_ratio` | — |
| `sensor` | guided 时是 | `mode`=guided/long，`long_after`，`types`[]，`rate`=normal/game/ui/fastest/微秒，`save_raw`，`raw_keep`，`tts` | `sensors/inventory.json`，`sensors/guided.csv`，`sensors/<key>.csv`，`sensors/raw/*` |
| `gnss` | prepare 时是 | `phases`=[prepare,ttff,static]，`prepare_timeout_s`，`continue_on_timeout`，`cold`/`warm`/`hot`（轮数），`round_timeout_s`，`location_note` | `gnss.nmea`，`gnss-status.csv`，`gnss-ttff.csv` |
| `wifi` | 否 | `scan`，`scan_interval_s`，`latency`，`latency_interval_s`，`latency_targets`[host:port]，`throughput`=none/pc/url，`pc_host`，`pc_port`，`url`，`tp_interval_s`，`tp_duration_s` | `wifi-scan.csv`，`wifi-aps.csv`（每次扫描每个热点一行：SSID、BSSID、信号、频率、信道、加密），`wifi-latency.csv`，`wifi-throughput.csv` |
| `bt` | 否 | `mode`=scan/connect/both，`target`（MAC），`scan_s`，`scan_interval_s`，`play_audio`，`volume` | `bt-scan.csv`，`bt-devices.csv`（每轮扫描每个设备一行：MAC、名称、最强信号、配对、可连接） |
| `camera` | place 时是 | `cameras`[]，`modes`=[auto,locked]，`shots`，`interval_ms`，`max_mp`，`phases`=[place,burst,stress]，`stress_interval_s`，`stress_switch`，`stress_reopen`，`place_note`，`shake_rad_s`，`light_change_ratio` | `photos/*.jpg` + `.json`，`camera-stress.csv`，`cameras.json` |

### 同一轮共用相机和麦克风

- 拍照（压力抓拍）+ 录像：两个模块各开一次相机会互相挤掉，所以电脑端把拍照并进录像模块：录像会话里多挂一个 JPEG Surface（尺寸不超过录像分辨率，LIMITED 级别保证支持），按 `snapshot_interval_s` 用 `TEMPLATE_VIDEO_SNAPSHOT` 抓拍，请求同时送到录像 Surface，录像不断帧。结果写 `camera-stress.csv`，照片 `photos/snap-*.jpg`。机器不支持这个组合时记 `snapshot_unsupported`，只录像。带摆位/连拍的拍照不能和录像同一轮。
- 录音 + 带声音的录像：只开一个 AudioRecord（`AudioHub`），每块 PCM 拷给录音分析和录像音轨。录像这时用 MediaCodec（输入 Surface）+ AAC + MediaMuxer 自己封装（MediaRecorder 不能接外部 PCM），采样率、声道和录音一致（`record.shared`、`camcorder.audio_shared/audio_rate/audio_channels`）。音视频按相机时间戳来源选开机或单调时间轴对齐。
- 手机端兜底：旧版电脑端没合并时，拍照和录像同时下发会跳过后启动的那个并记 `module_conflict`。

`agent-events.log` 的 `clock` 事件带 `epoch_ms`（手机墙钟），电脑端据此把开机毫秒换成本地时间。

### 录音回环的测量字段

每轮（`steps.json` 里的 `record.loop.repN`）：

- `signal_detected`：1 kHz 段比底噪高出 `min_snr_db` 才为 true；为 false 时 `latency_ms` 和 `bands` 为空。
- `latency_ms`：用 AudioTrack 和 AudioRecord 的时间戳对齐算出的声学路径延迟（DAC 输出到 ADC 采到）。拿不到时间戳时为空。
- `app_lag_ms`：录音缓冲里信号出现的位置，包含播放和录音的启动抖动，只作参考。
- `music_volume`：这一轮的媒体音量档位。有的机型（如 vivo）不允许程序改音量，第一步在音量为 0 时提示用户按音量键。

### Wi-Fi 吞吐量协议（「本机电脑」模式）

TestEngineer 的 `ThroughputServer` 实现服务端（默认端口 52100）：

1. 上行：客户端连上后发一行 `TE-TP1 UP <毫秒>`，连续发送数据这么长时间后关闭写方向；服务端读完回一行 `OK <字节数>`。
2. 下行：客户端新建连接发 `TE-TP1 DOWN <毫秒>`，服务端连续发送这么长时间后关闭连接。

## 代码结构

```text
app/src/main/java/com/testengineer/agent/
  LaunchActivity / AgentService / CommandReceiver / GuideActivity / HomeActivity（桌面入口：版本、状态、卸载按钮） / ModuleRegistry
  core/     RunFiles（原子写、追加写）、AgentRun、Plan、Protocol、Clock、EventLog、Stats、Dsp、L10n
  guide/    StepMachine（纯逻辑）、GuideDriver、Detectors（朝向、静止、旋转积分、遮挡计数、方向覆盖、六面法、振动）、GuidePanel、IllustrationView
  modules/  gpu media record memory sensor gnss wifi bt camera
app/src/test/  纯 Kotlin 部分的 JUnit 测试
```
