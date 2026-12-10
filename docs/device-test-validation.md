# 整机测试第 0 阶段真机验证

日期：2026-12-09。设备：vivo V2531A，序列号 `10CG790S9C002Q1`，Android 16（SDK 36），`uid=2000(shell)`，不是 root。电脑是 Windows PowerShell，命令都用 `adb -s 10CG790S9C002Q1`。

> **警告：屏幕亮度没有改回开始时的值。**
>
> | 设置 | 开始时 | 结束时 |
> |---|---|---|
> | `settings get system screen_off_timeout` | 300000 | 300000 |
> | `settings get global stay_on_while_plugged_in` | 15 | 15 |
> | `settings get system screen_brightness` | **74** | **71** |
> | `settings get system screen_brightness_mode` | 1（自动） | 1（自动） |
>
> 看门狗收尾时读回的亮度还是 74。之后自动亮度把它写成了 71。结束时执行 `settings put system screen_brightness 74`，读回仍是 71。超时、插电常亮和亮度模式没有偏离原值。屏幕最后是亮的（`mWakefulness=Awake`）。

## 结论摘要

没有发现「setsid 脱离后进程一定会被 vivo 清掉」这种会直接推翻运行器方案的问题。会动摇方案的是另一件事：**这台手机上 shell 改不了系统设置**。`settings put`、`cmd settings put`、`content update`、`content call` 都返回成功，但 `screen_off_timeout` 始终是 300000。拔线后靠「把屏幕超时改到很大」来防止休眠，这一条在这台机器上目前做不到。`svc power stayon` 没测，因为设置写不回去，不敢改 `stay_on_while_plugged_in`。

物理拔 USB 线没有测。下面第 1 项的 `adb kill-server` 只是重启电脑上的 adb 服务，不是拔线。

| 结论 | 项 |
|---|---|
| 通过 | 脱离 adb 会话后父进程变为 1，且心跳继续；重启 adb 服务后进程还在；空闲时 audio_flinger 计数不变；已有视频能查到 `_id` 和 `duration`；Monkey 黑名单的设置、电话、短信可以解析出来；子进程能把 `oom_score_adj` 改成 800；插着 USB 时灭屏 5 秒和 30 秒后，手机端 `sleep` 按时回来；`/sdcard/Download` 可写 |
| 部分通过 | 最小运行器和看门狗的进程机制成立，但屏幕超时实际上没改成功，所以看门狗的「改回去」没有经过一次真实的设置变化；通知能建出来，但 `bigText` 是空的，也撤不掉；timestats 能 dump，读不出开关；媒体库没有正在播放的位置；安装器要带文件地址才解析得到 |
| 失败 | shell 写入屏幕超时和亮度都不生效；`KEYCODE_CAMERA` 没有开始录像，而是拍了两张照片（已删除） |
| 未测 | 物理拔线；`device-helper.jar` 的 `stress-cpu`；lmkd 是否先回收缓存进程；`MemAvailable` 下限；视频或音频的循环播放；灭屏后拔线会不会把 `sleep` 冻住 |

手机上的原型目录 `/data/local/tmp/te-proto` 已删除。没有留下 te-proto 进程。`/data/local/tmp/te-device-helper.jar` 仍是 2026-11-11 的 3707 字节，没有覆盖。

## 开始时记下的设置

```
screen_off_timeout=300000
stay_on_while_plugged_in=15          （global；system 命名空间是 null）
screen_brightness=74
screen_brightness_mode=1
```

`locksettings get-disabled` 为 `false`（锁屏不是「无」，滑开锁还在）。`dumpsys lock_settings` 里 User 0 的 `Quality: 0`、`CredentialType: NONE`、`PasswordHandleCount: 0`。`dumpsys trust`：`deviceLocked=0`，`strongAuthRequired=0x0`。没有密码，所以做了灭屏测试。

## 1. 脱离 adb 会话

**做法。** 在 `/data/local/tmp/te-proto/hb.sh` 里每 2 秒写一行心跳（uptime、pid、ppid），用 `setsid sh ... </dev/null >/.../hb.err 2>&1 &` 启动。启动命令马上返回 `LAUNCHED`。再开一个 shell，读 `/proc/6812/status` 和心跳文件。然后在进程还在时执行 `adb kill-server`，紧接着 `adb start-server`。这不是拔 USB 线。最后核对 pid、命令行和 `/proc` 的 starttime，再 `kill`。

**原始输出摘要。** 新 shell 里 `/proc/6812/status` 为 `Pid: 6812`、`PPid: 1`、`State: S (sleeping)`。心跳从 `i=0 up=519464.89 pid=6812 ppid=1` 一直增加，间隔约 2.1 秒。`adb kill-server` 后服务重新起来，`get-state` 为 `device`。同一 pid 仍在，`PPid` 仍是 1，心跳已经写到 `i=25 up=519517.22`。停止时 `start_now=51946469 start_saved=51946469`，输出 `fingerprint_ok`、`stopped`。之后 `/proc/6812/status` 不存在。

**结论。** 通过。会话结束后父进程是 1，心跳还在涨。重启 adb 服务也不杀掉它。没有做物理拔线。

**影响。** 运行器、看门狗和负载进程能否脱离 adb。这一项支持「线断了手机端还在跑」，但只覆盖了 adb 服务重启，没有覆盖拔线后的休眠和厂商清理。

**替代。** 若以后拔线发现进程被清掉，再考虑手机端 APK。本次没有出现这个失败。

## 2. 最小运行器和看门狗

**做法。** 原型都在 `/data/local/tmp/te-proto/`，不加压。运行器每 5 秒追加一行心跳，并把 `state.json` 先写到 `state.json.tmp` 再 `mv`。启动时把四个设置写入 `restore.env`，然后执行 `settings put system screen_off_timeout 2147483647`。看门狗是运行器里再用 `setsid` 拉起的独立进程，每 60 秒核对运行器的命令行和 starttime。先让它跑过 90 秒，再核对指纹后 `kill -9` 运行器，等看门狗把设置写回去。

**原始输出摘要。** 运行器 pid `9049`，`PPid: 1`。心跳示例：`519772060 seq=0`，一直到 `519941810 seq=33`，大约 5.1 秒一行，共 34 行，实际活了约 170 秒。`state.json` 为 `{"status":"running","seq":33,"heartbeatUptimeMs":519941810}`，没有留下 `state.json.tmp`。`runner.out` 里是 `watchdog_launch_rc=0` 和 `timeout_after_set=300000`。看门狗 pid `9089`，活着的时候父进程是运行器 `9049`。日志间隔约 60.2 秒：`519772.00`、`519832.17`、`519892.35`、`519952.59` 都是 `runner_alive`。`kill -9` 前核对 `start_now=51977143 start_saved=51977143`，命令行是 `sh /data/local/tmp/te-proto/runner.sh`，输出 `runner_gone`、`watchdog_still_alive`。运行器消失后看门狗的 `PPid` 变成 1。下一次检查 `up=520012.83 runner_dead`，随后：

```
restored_timeout=300000
restored_stay=15
restored_bright=74
restored_mode=1
```

`state.json` 变成 `{"status":"failed","exitReason":"runner exited",...}`，`result.json` 为 `failed`，看门狗自己退出。

屏幕超时没有改成功。`2147483647` 读回仍是 300000。接着又试了 600000、1800000、3600000、7200000、86400000、2147483646、120000、90000，以及 `content update` 和 `content call --method PUT_system`，读回都是 300000。自定义键 `te_phase0_probe` 也写不进去（`settings get` 为 null，`content query` 无行）。`settings put system screen_brightness 75` 的返回码是 0，读回仍是 74。`/system/bin/settings` 只是一个 35 字节的包装，内容是 `cmd settings "$@"`。没有看到 avc 拒绝日志。

**结论。** 进程部分通过：运行器能脱离会话并持续写心跳和原子状态文件；`kill -9` 后看门狗还在，约一分钟后把状态写成失败并退出。设置部分失败：超时根本没改掉，看门狗执行了恢复命令，读回的也是原值，但这不能证明它能撤销一次真正的修改。

**影响。** 阶段 1 的看门狗可以按这个进程模型做。阶段 1 不能假设 shell 改得了 `screen_off_timeout`。拔线后只靠这项设置阻止休眠，在这台 vivo 上目前不成立。

**替代。** 先找一个 shell 真正写得动、并且能改回去的常亮办法，再写运行器。`svc power stayon` 没测。若系统设置对 shell 一律无效，就得换成有写设置权限的组件，或接受测试期间必须插着 USB。

## 3. 通知

**做法。** 先看 `cmd notification post --help`，再按计划里的参数发一条，用 `cmd notification list` 和 `dumpsys notification` 确认，然后试撤销。

**原始输出摘要。** 帮助文本里的参数是：

```
post [flags] <tag> <text>
  -t|--title <text>
  -S|--style <style> [styleargs]
样式包含 bigtext
```

实际执行的是 `cmd notification post -S bigtext -t TestEngineer te_phase0 'phase0 probe'`。`cmd notification list` 里有 `0|com.android.shell|2020|te_phase0|2000`。通知记录：`tag=te_phase0`，`android.title=TestEngineer`，`android.text=phase0 probe`，模板是 `BigTextStyle`，但 `android.bigText=null`。通道 `shell_cmd`，importance 3，`flags=0`，`isNoisy=true`，超时 `PT72H`。`cmd notification` 的子命令里没有 cancel。试了 `cancel` 和 `remove`，都是 `Unknown command`。结束时这条通知还在。

**结论。** 能建出通知。计划里的 `-S bigtext -t` 在这台机器上是合法参数，但大文本字段是空的，正文在 `android.text`。发通知时系统按通道响了一声，音量设置没有改。撤不掉。

**影响。** 阶段 1 可以用这条命令显示测试状态。界面文案要放在 `<text>` 里，不要指望 `bigText` 有内容。结束时如果还要清掉通知，shell 做不到，只能等用户划掉，或等 72 小时超时。

**替代。** 正文就用 `-t` 加位置参数里的文本。撤销要等以后有取消命令，或在界面上写明测试通知需要手动划掉。

## 4. 加压进程的存活机制

**做法。** 先确认现有 jar 没有 stress 命令，不把它当成已经测过。再用一个 `setsid` 的 shell 循环代替：每 2 秒写一行计数。启动命令返回后，另开 shell 看父进程和计数，然后按指纹杀掉。

**原始输出摘要。** `/data/local/tmp/te-device-helper.jar` 大小 3707 字节，`toybox strings` 里没有 `stress`。仓库里的 helper 源码只有 `AppInfoDump`，入口是包列表，不是加压。成功的那次：pid `8620`，`/proc/8620/status` 的 `PPid: 1`，心跳 `i=0 up=519699.80 ppid=1` 一直涨到 `i=6`。停止时 `start_now=51969961` 与保存值一致，`fingerprint_ok`，随后进程不在。

另有一次不成功的启动：`adb shell` 没有马上返回，进程 pid `7979` 的父进程一直是当时的 shell `7960`，循环自己跑完 30 次后退出。父 shell 不退出时，进程不会变成 init 的子进程。

**结论。** shell 循环在启动命令真正返回之后能脱离并继续活着。`stress-cpu` 没有测，要等 jar 增加这个命令后再测。

**影响。** CPU、内存、存储加压进程可以沿用同一套 `setsid`，但电脑端的启动命令必须马上返回，不能等着子进程。jar 里的加压实现本身仍是空的。

**替代。** 启动后用「命令已返回 + 新 shell 里父进程是 1」做自检。加压逻辑仍按计划加到单独的 jar 副本里，不要写现有的 `/data/local/tmp/te-device-helper.jar`。

## 5. timestats

**做法。** 先找开关状态：`dumpsys SurfaceFlinger --timestats`、`--timestats --help`、`--timestats -help`，以及普通 `dumpsys SurfaceFlinger` 里的 `TimeStats miniDump`。没有执行 `-enable`，也没有执行 `-disable`。然后 `-dump`，只摘计数。

**原始输出摘要。** 不带 `-dump` 的 `--timestats` 和 `-help` 都没有输出。`miniDump` 只有两行：`Number of layers currently being tracked is 4`，`Number of layers in the stats pool is 3`。全文里没有 `enabled` 或 `disabled`。`-dump` 直接有数，不需要先 `-enable`。一次摘录：

```
statsStart = 1796806922
statsEnd = 1796808782
totalFrames = 1633452
missedFrames = 28777
```

更早一次是 `totalFrames = 1633244`、`missedFrames = 28731`。计数已经很大，丢帧约占 1.76%，而且两次 dump 之间还在涨。`displayOnTime` 在更早一份完整头里是 `67554180 ms`。

**结论。** 读不出原始开关。dump 可用，计数在测试前就已经在累计，只能看增量。因为没读到原状态，所以没有去开关它。

**影响。** 视频丢帧可以按计划用 `-dump` 的增量。结束时如果实现方调用了 `-enable`，这里仍然无法判断该不该 `-disable`。按原计划：读不出就不要 `-disable`。

**替代。** 开始和结束都各 dump 一次，用差值。不要在结束时 `-disable`，除非以后找到了读开关的办法并确认原来是关的。

## 6. audio_flinger

**做法。** 不播放声音。在手机上 `dumpsys media.audio_flinger`，隔 4 秒再读一次，只看输出线程的 `underruns`、`writeErrors`、`Total writes`。

**原始输出摘要。** 两次一样：

| 线程 | Standby | Total writes | writeErrors | underruns | partial | empty |
|---|---|---|---|---|---|---|
| AudioOut_D | yes | 201122 | 0 | 49 | 0 | 36 |
| AudioOut_15 | yes | 0 | 这一行没有单独的 writeErrors/underruns |  | 0 | 0 |
| AudioOut_1D | yes | 9898 | 这一行没有单独的 writeErrors/underruns |  | 0 | 0 |

输出线程当时是待机。AudioOut_D 的 underruns 停在 49，不是 0，但 4 秒内没有增加。

**结论。** 空闲时这些计数不变。没有为了让它变化去放声音，所以不知道播放时会不会涨、会不会归零。

**影响。** 音频测试可以读这几个字段。报告里仍要写明这是整机输出线程，不单是被测播放器。空闲基线不会自己乱跳，至少在这 4 秒里是这样。

**替代。** 真正的增量要等阶段 2 播放音频时再采。这次不能当成播放期的结果。

## 7. 媒体库和播放位置

**做法。** 只查手机上已有的文件，不下载、不推送。`content query` 视频和音频的 `_id`、`duration`、`_data`。再看 `dumpsys media_session` 里有没有播放位置。没有打开正在使用的应用，也没有做循环播放。

**原始输出摘要。** 限定目录的 `find` 没有命中；视频实际在相册目录里，媒体库查得到。视频查询的前几行：

```
_id=171473, duration=19528, _data=/storage/emulated/0/Pictures/WeiXin/wx_camera_1796800617585.mp4
_id=171450, duration=23228, ...
_id=170982, duration=54923, _data=.../Pictures/Screenshots/Screenrecording_20261127_193126.mp4
```

音频查询：`No result found.` 媒体会话里只有 `package=com.android.server.telecom`，`state=null`，`metadata: null`。没有 `position`。

**结论。** 已有视频可以查到 `_id` 和 `duration`。没有已索引的音频。当前没有可用的播放位置。循环播放未测。

**影响。** 视频测试可以用媒体库时长。播完和中断的区分还依赖 `media_session` 的 position；这次会话里没有播放器，不能说 position 可信。音频文件需要用户另外指定，这台手机的媒体库里现在没有。

**替代。** 没有 position 时按计划记成「重新打开（原因未知）」。循环播放留到阶段 2，用用户指定的文件，不要为了验证去打开用户正在看的应用。

## 8. Monkey 黑名单默认包名

**做法。** 只解析，不运行 monkey。用 `cmd package resolve-activity --brief`、`cmd package query-activities`、`cmd role get-role-holders` 和 `pm path`。

**原始输出摘要。**

| 目标 | 结果 |
|---|---|
| 设置 `android.settings.SETTINGS` | `com.android.settings/.homepage.SettingsHomepageActivity` |
| 设置启动器 | `com.android.settings/.Settings` |
| 电话 `android.intent.action.DIAL` 和 `CALL_BUTTON` | `com.android.contacts/com.android.dialer.BBKTwelveKeyDialer` |
| 角色 `android.app.role.DIALER` | `com.android.contacts` |
| 短信 `SENDTO` + `sms:` | `com.android.mms/.ui.ComposeMessageActivity` |
| 短信 `APP_MESSAGING` | `com.android.mms/.ui.ConversationList` |
| 角色 `android.app.role.SMS` | `com.android.mms` |
| `INSTALL_PACKAGE`，不带数据和类型 | `No activity found`；加上 apk 的 MIME 仍然 `No activities found` |
| `VIEW` + `application/vnd.android.package-archive`，不带数据 | `com.android.filemanager/.ViewNonCompressedFilePositionActivity` |
| 同上，再加 `file:///sdcard/Download/none.apk` | 优先 `com.android.packageinstaller/.InstallStart`；文件管理器是第二条 |

`pm path com.android.packageinstaller` 有系统包。`com.android.incallui` 也在，但拨号 Intent 没有解析到它。

**结论。** 设置、电话、短信都能按 Intent 或角色得到包名。安装器不能只靠 `INSTALL_PACKAGE` 空 Intent；要带 apk 的 MIME 和一个 `file://` 数据，才会落到 `com.android.packageinstaller`。没有跑 monkey。

**影响。** 全系统 Monkey 的默认黑名单应写入解析结果：`com.android.settings`、`com.android.contacts`、`com.android.mms`、`com.android.packageinstaller`。不要把文件管理器当成安装器写进默认名单，除非用户自己加上。

**替代。** 安装器解析时使用 `VIEW` + apk MIME + 一个占位 `file://` URI。另外把已安装的 `com.android.incallui` 作为补充项，因为通话界面不是拨号 Intent 的解析结果。

## 9. oom_score_adj 和建议默认值

**做法。** 只在一个马上退出的子 shell 里改自己的 `/proc/self/oom_score_adj`，不改 adbd，也不去分配内存。lmkd 的回收顺序和 `MemAvailable` 下限按要求不压测，只根据只读信息给建议。

**原始输出摘要。**

```
parent_adj=-1000
child_pid=4742 before=-1000
write_rc=0
after=800
stderr=
parent_adj_after=-1000
```

`dumpsys activity oom` 的等级：

```
0    FOREGROUND_APP_ADJ
100  VISIBLE_APP_ADJ
200  PERCEPTIBLE_APP_ADJ
700  PREVIOUS_APP_ADJ
800  SERVICE_B_ADJ
900  CACHED_APP_MIN_ADJ
999  CACHED_APP_MAX_ADJ
```

`/proc/meminfo`：`MemTotal 5643188 kB`，`MemAvailable 2338320 kB`，`SwapTotal 6291452 kB`，`SwapFree 4034844 kB`。`lmkd` 在跑。`ro.lmk.kill_heaviest_task=true`，`ro.lmk.use_minfree_levels=false`。缓存档的 minfree 显示到 `322560K`（约 315 MB）。`ps` 不支持 `ADJ` 列，没有用它统计进程。

**结论。** 子进程能把自己的 `oom_score_adj` 从 -1000 改到 800，父 shell 不变。lmkd 会不会先杀缓存进程，这次没有测。`MemAvailable` 下限也没有测。

**建议（不是实测）。** 加压进程的默认值用 **850**，而不是和 `SERVICE_B_ADJ` 重合的 800。850 落在 800 和缓存下限 900 之间：缓存进程（900–999）的分数更高，按这张表会先被考虑；前台是 0。850 本身没有写过，只写过 800。`MemAvailable` 下限建议 **768 MB**（约这台机器内存的 14%，高于表里约 315 MB 的缓存水位）。阶段 4 再实测，低于下限就释放内存并记事件。

**影响。** 内存加压可以在启动后抬高自己的 `oom_score_adj`。运行器和看门狗保持 -1000。在阶段 4 验证回收顺序之前，不要把 800 或 850 说成已经证明「只会先杀缓存进程」。

**替代。** 阶段 4 用只影响测试进程的短时占用，对照 `dumpsys activity lru` 和 lmkd 日志。下限先用 768 MB，界面上允许改。

## 10. 亮灭屏

**做法。** 放在最后。再次确认 `CredentialType: NONE` 后，发 `KEYCODE_SLEEP`。1 秒后看 `mWakefulness`。确认已经 `Asleep`，才用手机上的 `sleep 5` 和 `sleep 30` 测时，差值只取 `/proc/uptime`，并附带手机自己的 `date +%s` 作对照，不用电脑时钟。中间和结束都 `KEYCODE_WAKEUP`，再 `wm dismiss-keyguard`。全程 USB 插着，`stay_on_while_plugged_in` 仍是 15。没有改这个值。

**原始输出摘要。**

```
mWakefulness=Awake          （灭屏前）
after_sleep_1s mWakefulness=Asleep
uptime_delta5=5.100
date_delta5=5
mWakefulness=Awake          （唤醒后）
after_sleep2_1s mWakefulness=Asleep
uptime_delta30=30.140
date_delta30=30
```

脚本退出时的清理再次唤醒。结束后单独读到 `mWakefulness=Awake`。

**结论。** 没有密码，灭屏键有效。插着 USB、插电常亮为 15 时，灭屏约 5 秒和约 30 秒，手机端 `sleep` 都按时回来，偏差在 0.2 秒以内。这不能说明拔线之后也会这样。

**影响。** 亮灭屏循环在「保持 USB 连接」时，5 秒和 30 秒的灭屏都没有把 `sleep` 冻住。拔线后的休眠仍是原计划里的风险，这次没有证据可以取消它。

**替代。** 界面上把「拔线后的灭屏」继续标成需要连接，直到有一次真实拔线的计时。物理拔线的做法见文末。

## 11. 相机

**做法。** `cmd package resolve-activity -a android.media.action.VIDEO_CAMERA`，然后 `am start` 同一个 action。发一次 `KEYCODE_CAMERA`，等 3 秒再等 2 秒，看有没有新的视频文件、大小是否增长。再发一次按键当作停止。没有用坐标去点。最后发了一次 `KEYCODE_BACK`。

**原始输出摘要。** 解析结果是 `com.android.camera/.VideoCamera`。`am start` 的输出是：`Warning: Activity not started, its current task has been brought to the front`。前台却是 `com.android.camera/.CameraActivity`，不是 `VideoCamera`。两次按键之后没有新的 mp4、3gp、mkv 或 webm。DCIM 里新出现两张照片，时间是 01:48，对应两次按键：

```
/sdcard/DCIM/Camera/IMG_20261209_014839.jpg    1589044 字节
/sdcard/DCIM/Camera/IMG_20261209_014845.jpg    1021916 字节
```

这两张已删除。删除后文件不在了。同目录里测试前就有的照片还在，没有逐个列出。媒体库里当时还没有这两张的记录。结束后前台是启动器。

**结论。** 失败。快门键在当前这个相机界面上拍的是照片，不是录像，文件大小也不是录像在增长。`VIDEO_CAMERA` 只把已经存在的相机任务带到前台，没有切到录像 Activity。

**影响。** 阶段 6 的录像不能默认「发 KEYCODE_CAMERA 就会开始录像」。这一项本来就是实验性的。

**替代。** 下次显式启动组件 `com.android.camera/.VideoCamera`，再看按键。若仍然无效，就用计划里的办法：测试前由用户点一次录像按钮，记下坐标，之后用 `input tap`。不要在没记录坐标时随机点击。

## 12. Download 可写

**做法。** 写一个 13 字节的小文件再删除。

**原始输出摘要。** `write_rc=0`。`/sdcard/Download/te-phase0-write-probe.txt` 为 `-rw-rw----`，13 字节，内容 `te-phase0-ok`。`rm_rc=0`，之后文件不在。

**结论。** 通过。

**影响。** 视频、音频和存储测试可以把文件放到 `/sdcard/Download`。存储测试本身这次没有做大文件读写。

**替代。** 不需要。

## 物理拔线（未测）

没有拔 USB 线，也没有留一个长时间进程等着拔。`adb kill-server` 只断开并重启电脑上的 adb 服务，手机端心跳进程在那次重启后还在，这不能代替拔线。拔线后还会多出两件没测的事：系统会不会清掉 shell 后台进程，以及灭屏或空闲后会不会进深度休眠。

建议配合方式：另开一次短测试，不要和日常使用叠在一起。手机端用 `setsid` 起一个写心跳的脚本，电脑确认父进程已经是 1 之后，在大约 10 分钟里把 USB 拔掉 5 分钟再插上。插上后看进程是否还在、父进程是否仍是 1、心跳的 uptime 是否连续。若要同时看休眠，拔线期间不要点亮屏幕，插上后用 uptime 判断中间有没有大段空白。这次验证把原型目录删了，所以现在没有这样的进程在跑。

## 结束时的手机状态

- 屏幕亮着，`mWakefulness=Awake`。
- 超时 300000，插电常亮 15，亮度模式 1，亮度 71（原值 74，见文首警告）。
- `/data/local/tmp/te-proto` 不存在。
- 没有 te-proto 脚本进程。检查进程列表时，唯一含这个字符串的是当时那条 `grep` 自己。
- `/data/local/tmp/te-device-helper.jar` 仍为 3707 字节，日期 2026-11-11 18:22。
- 通知还在：`0|com.android.shell|2020|te_phase0|2000`，标题 `TestEngineer`，正文 `phase0 probe`。请从通知栏划掉。

## APK（A0 技术验证）

日期：2026-12-09。设备同上（vivo V2531A，Android 16）。APK 是 `tools/device-agent` 的 release 构建（R8 压缩、不混淆），验证过程中先用临时调试签名安装，最后换成仓库里的正式签名（`signing/terminalv3.jks`）：卸载旧包后 `adb install -r -g te-agent.apk` 成功，idle 和 GPU 模块冒烟测试通过。手机端模块都走真实的 `am start` 和广播命令，数据从 `/sdcard/Android/media/com.testengineer.agent/runs/<runId>/` 读回。

| 结论 | 项 |
|---|---|
| 通过 | `adb install -r -g` 不需要手机上确认；`-g` 授予了相机、麦克风、定位和 `HIGH_SAMPLING_RATE_SENSORS`；deviceidle 白名单能加上；adb shell 能读写数据目录，stop 文件有效；Android 16 上从 Activity 启动相机、麦克风类型的前台服务被允许；`elapsedRealtime` 和 shell 读的 `/proc/uptime` 一致；`eglSwapInterval(0)` 生效；GNSS `delete_aiding_data` 返回成功，支持原始测量；`UNPROCESSED` 音频源可用 |
| 部分通过 | 媒体音量不能由程序修改（见下文），回环测试改成请用户按音量键；vivo `fast_freezer` 会冻结常驻的前台服务进程，每次运行结束后进程自杀可以避开，长时间拔线的表现还没测 |
| 未测 | 拔线 30 分钟后前台服务是否存活；vivo「后台高耗电」开关是否必须手动打开；离屏渲染在灭屏后是否被限速；其他应用占用麦克风时录音是收到回调还是静默录到空数据；蓝牙连接稳定性（没有可配对的耳机） |

### 安装、授权和保活

- `adb install -r -g te-agent.apk` 直接返回 `Success`，手机上没有弹确认框。
- `dumpsys deviceidle whitelist +com.testengineer.agent` 返回 `Added`，读回列表里有 `user,com.testengineer.agent,10341`。
- `cmd appops set ... RUN_ANY_IN_BACKGROUND allow` 和 `RUN_IN_BACKGROUND allow` 没有报错；`cmd appops get` 显示 `No operations`、默认 `allow`，也就是这两项本来就允许。
- **vivo `fast_freezer`**：前台服务跑完一次后进程留着，下一次 `am start` 时进程已被冻结，`LaunchActivity` 收不到 Intent，表现为卡住没有任何输出。现在的做法是每次运行结束、服务停掉 1.5 秒后，如果没有新的运行，就自己结束进程。之后本次验证的连续运行没有再卡住。运行中（前台服务持有唤醒锁）没有观察到被冻结，但只在插着 USB 的情况下验证过。

### 控制和数据

- adb shell 对 `/sdcard/Android/media/com.testengineer.agent/` 能读也能写，`touch runs/<id>/stop` 后 1 秒内结束，结束原因 `stop_file`。
- `LaunchActivity` 和 `CommandReceiver` 用 `android.permission.DUMP` 保护，adb shell 能调用，其他应用不能。
- APP 进程读不了 `/proc/uptime`（权限拒绝），但 `SystemClock.elapsedRealtime()` 和 shell 侧 `/proc/uptime` 换算后差值在几毫秒内，所以截止时间直接用 `--el deadline_elapsed_ms` 传 elapsed 毫秒。`agent-state.json` 里的 `uptime` 记为 -1。

### 各模块的实测要点

- **GPU**：`eglSwapInterval(0)` 生效，帧率不再锁 60。Adreno 613 在中档负载下约 12 fps，可以作为压力级别的参考。
- **传感器**：proximity 只有唤醒型（maxRange 1）；有一个 vendor 传感器的类型字符串为空，清单里用类型编号兜底。注册失败的传感器记为失败，不阻塞后续步骤。引导式检查中跳过或超时的步骤不保留测量值，六面校准只用完成的面计算。
- **GNSS**：`delete_aiding_data` 返回 true；`hasMeasurements()` 为 true；室内可见 49 颗卫星，但没有定位。冷启动轮次是否真的变长要在窗边验证。准备阶段的界面显示可见数、参与定位数、前 4 名载噪比和各星座计数，`skip` 命令能跳到下一阶段。
- **相机**：Camera2 只列出 2 个摄像头（`0` 后置、`1` 前置），没有单独暴露的物理摄像头。后置是 LIMITED 级别，支持 MANUAL_SENSOR；13 MP 以内最大 JPEG 为 4096x3072。压力模式前后摄轮换、每次重新打开，7 张全部成功，打开中位数 267 毫秒，拍照中位数 552 毫秒。
- **视频**：`force_sw` 时两路都选到 `c2.android.avc.decoder`（软件），0 丢帧。
- **内存**：`largeMemoryClass` 为 512 MB，direct buffer 和 Java 堆共用这个上限，所以 Java 层加压用专门的线程分块申请并记录被拒绝时的占用量。
- **录音回环**：
  - 测试时手机媒体音量为 0，扬声器没声，三轮 1 kHz 电平都在底噪以下。现在 1 kHz 段比底噪高不到 10 dB 时记 `signal_detected=false`，延迟和频段置空。
  - 程序调用 `setStreamVolume` 不报错但不生效，`cmd media_session volume --set` 同样不生效，只有按音量键能改。所以回环第一步在媒体音量为 0 时提示用户按音量键，结果里记下每轮的 `music_volume`。如果程序确实改过音量，结束时会改回原值。
  - 应用层时延（从调用播放到录到信号）每轮相差 100 毫秒以上，不能当延迟用。改用 AudioTrack 和 AudioRecord 的时间戳对齐后，媒体音量 8/15 时声学路径延迟为 23–28 毫秒，三轮差 4.7 毫秒，1 kHz 电平差 0.1 dB，SNR 约 26 dB。

### 对主计划和 APK 计划的影响

- 回环测试要人配合调音量，PC 端准备清单里加一条「媒体音量调到一半左右」。
- 拔线 30 分钟存活和「后台高耗电」开关仍是 A1 的验收项，这次没有覆盖。

## V3：已安装的 Agent 0.1.0 和 shell 加压

日期：2026-12-09。设备：V3，序列号 `KKSTBF016882`，Android 13（SDK 33），8 核，Mali-G57，内存总量 8 GB。包名 `com.testengineer.agent`，versionName 0.1.0。全程插着 USB，屏幕由投屏保持唤醒。测完后 Wi-Fi 是关的（`settings get global wifi_on` 为 0），蓝牙状态是 OFF。没有重启手机，没有跑 Monkey，没有把可用内存打到保护线以下。

每个模块都用 `am start -W` 拉起，到 `agent-result.json` 出现再拉回。下面的数字来自各次的 `agent-result.json`。

| 模块 | 结果 | 实测 |
|---|---|---|
| 空闲 | 通过 | 10 次心跳，`deadline` 结束，约 10.3 秒 |
| GPU 离屏 high | 通过 | Mali-G57，1080×2408，160×6，16 帧，约 1.1 fps。帧率低是因为每帧计算量很大（约 37G），进程正常结束 |
| GPU 屏上 medium | 通过 | 64×4，60 帧，约 4.2 fps，`eglSwapInterval(0)` 为 true |
| 提示音 | 通过 | 欠载 0，漂移 6 ms，错误 0 |
| 录音（不保存文件） | 部分通过 | 48 kHz 单声道 11.9 秒，间隙 0，削波 0。电平均为 -69 dBFS，是底噪，没有人声或回环信号 |
| 传感器长采样 | 通过 | 14 个传感器，约 48–52 Hz（气压 24 Hz），间隙 0，非法值 0 |
| 内存 128 MB | 通过 | Java 64 MB + direct 64 MB，没有 OOM，没有 `onTrimMemory` |
| GNSS 静态 | 部分通过 | 17 秒，定位率 0。`hasMeasurements` 为 true，但这段时间没有原始测量事件。室内，没有到窗边 |
| Wi-Fi | 部分通过 | 扫描 3 次、失败 0，看到 32–36 个热点（约 24 个 2.4 GHz、12 个 5 GHz）。没有连上网络，所以没有 RSSI 和延迟 |
| 蓝牙扫描 | 部分通过 | 扫描 3 次、失败 0，设备数中位数 13.5。没有耳机，没有做连接稳定性 |
| 录像 | 通过 | 1280×720@30 H.264，2 段都可读，560 帧，丢帧 0，错误 0 |
| 相机压力 | 通过 | 3 张都成功，打开中位数 268 ms，快门中位数 1355 ms，失败 0 |
| 视频播放 | 通过 | 播放上面那段录像，硬解 `c2.unisoc.avc.decoder`，丢帧 0，停顿 0，循环 1 次约 9.4 秒 |
| 停止广播 | 通过 | `reason=stop_command`，约 3.9 秒 |
| 停止文件 | 通过 | `reason=stop_file`，约 4.3 秒 |

应用进程读不到 `/proc/uptime`，`heartbeatUptimeMs` 是 -1，和 vivo 上一样。心跳大约每秒写一次。紧挨着一次心跳读 `/proc/uptime`，差 0.5–0.7 秒，落在一个心跳周期里；GPU 结束那次只差 27 毫秒。不能把 0.5 秒当成两套时钟的固定偏差。

Shell 加压用当前的 `device-helper.jar`，类是 `StressCpu` 和 `StressMem`，目录 `/data/local/tmp/te/`，和正在跑的应用列表 jar 分开。

- CPU：8 线程，负载 100，进程自己退出。加压过程中隔 3 秒采的两次 `/proc/stat`，忙占比约 99.4%（总增量 2445，idle+iowait 只增加 14）。
- 内存：上限 128 MB，`oom_score_adj` 850。可用内存从 5412384 KB 降到 5252280 KB（约 156 MB），分配记录是 64 MB 然后 128 MB，进程退出后回到 5411948 KB。

没有测：物理拔线、30 分钟脱机、引导式摆位、录音回环、蓝牙连接、室外 GNSS、软件解码、Monkey、存储读写、灭屏循环、重启和待机电流。`am force-stop` 只在脚本收尾时用过，没有单独造一次「结果文件一直不出现」的超时。

### V3：5 分钟 CPU 加压

同一台 V3，运行器版本 5，编号 `v3-cpu5m-20261209-193549`。计划时长 300 秒，采样间隔 5 秒，8 线程、占空比 100，同时记录 CPU、内存和电池温度。没有占内存。手机时间 19:35:50 到 19:40:53，`elapsedMs` 303350，结束原因是「到达设定时长」，保护线没有触发。设置恢复后读回和原值一致。加压进程写出 `done` 后退出，活动锁已清掉。

- 采样 45 行，相邻两行最大间隔 7.1 秒。
- 前大约 3.5 分钟，相邻采样的 CPU 忙占比约 99.9%。从第 212 秒起到结束降到 86.5%–89.5%。44 段平均 94.4%。
- 后段有核从 2.21 GHz 落到 1.85 GHz，个别采样里一核到 614 MHz。热状态一直是 0。电池温度采样 33.2–34.4°C，结束后约一分钟读到 35.3°C。皮肤、CPU、GPU 温度字段全程为空。
- 电量 97% 到 96%，USB 供电。电压从 4329 mV 掉到大约 4212 mV。
- 可用内存一直在 5297188–5318300 KB，大约 5.2 GB。这次没有分配内存。

### V3：3 分钟 Wi-Fi、蓝牙、定位

同一台 V3。开跑前把手机端组件从 0.1.0 覆盖安装成 0.3.0（versionCode 3）。运行器版本 7，编号 `v3-signal-20261210-060908`。三个模块一起跑：Wi-Fi 扫描加延迟、蓝牙扫描、定位静态。同时采样 CPU、内存和温度，没有加压。手机时间 06:09:09 到 06:12:19，运行器 `elapsedMs` 189670，结束原因是「到达设定时长」。手机端 `durationMs` 178991，`status=completed`，`reason=deadline`，`lastError` 为空。设置恢复后读回和原值一致。测完已把 Wi-Fi 和蓝牙关掉。

- Wi-Fi 开着但没有连上网络（SSID 未知，状态 DISCONNECTED）。结果里扫描 6 次、失败 0。扫描表有 7 行，热点数 28–33，其中 2.4 GHz 约 17–21 个、5 GHz 约 11–13 个、6 GHz 为 0。没有关联，所以 RSSI、延迟和吞吐都是空的。延迟表只有表头。
- 蓝牙扫描 9 次、失败 0。每次看到 9–12 台设备，中位数 10。没有连接目标。
- 定位静态 178 秒，有定位 0 秒，定位率 0。状态表 178 行，可见卫星和使用卫星全程是 0，没有纬度经度。`rawMeasurementsSupported` 为 true，原始测量事件 0。室内，天线没有看到卫星。
- 电量保持 100%。电池温度 32.9–33.0°C。
