#!/system/bin/sh
# te-common 1
# 采样、通知、设置保存与恢复、增量拉取。由 runner.sh / watchdog.sh source。
# 直接执行时：sh common.sh sample < 原始段文本；sh common.sh pull <文件> <字节偏移>

TE_SAMPLE_HEADER='uptime,epoch,cpuTotal,cpuIdle,memTotalKb,memAvailableKb,swapFreeKb,batteryLevel,batteryTempDeci,plugged,voltageMv,currentUa,thermalStatus,skinC,cpuC,gpuC,freqs'

te_uptime_ms() {
  awk '{ printf "%d\n", $1 * 1000 }' /proc/uptime
}

te_starttime() {
  sed -n 's/.*) //p' "/proc/$1/stat" 2>/dev/null | awk 'NR==1 { print $20 }'
}

te_pid_matches() {
  local file=$1
  local pid start now
  [ -f "$file" ] || return 1
  pid=$(awk 'NR==1 { print $1 }' "$file")
  start=$(awk 'NR==1 { print $2 }' "$file")
  [ -n "$pid" ] && [ -n "$start" ] || return 1
  [ -d "/proc/$pid" ] || return 1
  now=$(te_starttime "$pid")
  [ "$now" = "$start" ]
}

te_write_pid() {
  local dest=$1
  local pid=$2
  local start cmd
  start=$(te_starttime "$pid")
  cmd=$(LC_ALL=C awk 'BEGIN { RS = "\0"; ORS = " " } { print }' "/proc/$pid/cmdline" 2>/dev/null || true)
  printf '%s %s %s\n' "$pid" "$start" "$cmd" > "$dest"
}

te_kill_pidfile() {
  local file=$1
  local pid
  te_pid_matches "$file" || return 0
  pid=$(awk 'NR==1 { print $1 }' "$file")
  kill "$pid" 2>/dev/null || true
  sleep 1
  if te_pid_matches "$file"; then
    kill -9 "$pid" 2>/dev/null || true
  fi
}

te_stop_load() {
  if [ -z "${RUN_DIR:-}" ]; then
    return 0
  fi
  if [ -d "$RUN_DIR" ]; then
    printf '1\n' > "$RUN_DIR/load.stop"
  fi
  if [ -f "$RUN_DIR/load.pid" ]; then
    te_kill_pidfile "$RUN_DIR/load.pid"
  fi
  if [ -f "$RUN_DIR/cpu.pid" ]; then
    te_kill_pidfile "$RUN_DIR/cpu.pid"
  fi
  if command -v agent_stop >/dev/null 2>&1; then
    agent_stop || true
  fi
}

te_clear_lock() {
  local lock=/data/local/tmp/te/runs/active
  local id
  [ -f "$lock" ] || return 0
  id=$(awk 'NR==1 { print $1 }' "$lock")
  if [ "$id" = "${TE_RUN_ID:-}" ]; then
    rm -f "$lock"
  fi
}

te_json_get() {
  local key=$1
  local file=$2
  [ -f "$file" ] || return 0
  awk -v k="$key" '
    BEGIN { q = sprintf("%c", 34) }
    {
      key = q k q
      p = index($0, key)
      if (p == 0) next
      rest = substr($0, p + length(key))
      sub(/^[^:]*:[[:space:]]*/, "", rest)
      if (substr(rest, 1, 1) == q) {
        rest = substr(rest, 2)
        sub(q ".*", "", rest)
      } else {
        sub(/[,}[:space:]].*/, "", rest)
      }
      print rest
      exit
    }
  ' "$file"
}

te_hhmm() {
  local sec=$(($1 / 1000))
  local h=$((sec / 3600))
  local m=$(((sec % 3600) / 60))
  printf '%02d:%02d' "$h" "$m"
}

te_type_label() {
  local label
  if [ "${TE_STRESS_CPU:-0}" = 1 ] && [ "${TE_STRESS_MEM:-0}" = 1 ]; then
    label='CPU 和内存压力'
  elif [ "${TE_STRESS_CPU:-0}" = 1 ]; then
    label='CPU 压力'
  elif [ "${TE_STRESS_MEM:-0}" = 1 ]; then
    label='内存压力'
  else
    case "${TE_TYPE:-}" in
      sample) label='仅采样' ;;
      *) label=${TE_TYPE:-test} ;;
    esac
  fi
  if [ -n "${TE_AGENT_MODULE:-}" ]; then
    printf '%s · %s' "$label" "$TE_AGENT_MODULE"
  else
    printf '%s' "$label"
  fi
}

# 正文在位置参数里。bigtext 在这台 vivo 上是空的。通道会出声，只在开始和结束各发一次。
te_notify() {
  cmd notification post -S bigtext -t "TestEngineer" te_test "$1" >/dev/null 2>&1 || true
}

te_notify_done() {
  local label clock tail extra
  label=$(te_type_label)
  clock=$(te_hhmm "$1")
  case "$2" in
    stopped) tail='已停止' ;;
    guard_stopped) tail='保护停止' ;;
    failed) tail='异常退出' ;;
    *) tail='已完成' ;;
  esac
  if [ "${TE_RESTORE_OK:-0}" = 1 ]; then
    extra='设置读回与原值一致'
  else
    extra='设置读回与原值不一致'
  fi
  te_notify "$label · $tail · $clock · $extra"
}

te_event() {
  local now
  now=$(te_uptime_ms)
  printf '%s\t%s\t%s\n' "$now" "$1" "$2" >> "$RUN_DIR/events.log"
  EVENT_ROWS=$((${EVENT_ROWS:-0} + 1))
  LAST_EVENT=$(printf '%s %s' "$1" "$2" | tr -d '"\\')
}

te_sq() {
  printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"
}

te_put_setting() {
  local ns=$1
  local key=$2
  local val=$3
  if [ -z "$val" ] || [ "$val" = "null" ]; then
    settings delete "$ns" "$key" >/dev/null 2>&1 || true
  else
    settings put "$ns" "$key" "$val"
  fi
}

te_save_settings() {
  local timeout mode bright stay vol
  timeout=$(settings get system screen_off_timeout 2>/dev/null | tr -d '\r' || true)
  mode=$(settings get system screen_brightness_mode 2>/dev/null | tr -d '\r' || true)
  bright=$(settings get system screen_brightness 2>/dev/null | tr -d '\r' || true)
  stay=$(settings get global stay_on_while_plugged_in 2>/dev/null | tr -d '\r' || true)
  vol=
  if [ "${TE_TOUCH_VOLUME:-0}" = 1 ]; then
    vol=$(cmd media_session volume --stream 3 --get 2>/dev/null | awk '
      {
        for (i = 1; i <= NF; i++) {
          if ($i ~ /^[0-9]+$/ && v == "") v = $i
        }
      }
      END { print v }
    ')
  fi
  {
    printf 'TE_ORIG_SCREEN_OFF_TIMEOUT=%s\n' "$(te_sq "$timeout")"
    printf 'TE_ORIG_BRIGHTNESS_MODE=%s\n' "$(te_sq "$mode")"
    printf 'TE_ORIG_BRIGHTNESS=%s\n' "$(te_sq "$bright")"
    printf 'TE_ORIG_STAY_ON=%s\n' "$(te_sq "$stay")"
    printf 'TE_ORIG_VOLUME=%s\n' "$(te_sq "$vol")"
    printf 'TE_ORIG_WIFI=%s\n' "$(te_sq "$(te_read_setting global wifi_on)")"
    printf 'TE_ORIG_BT=%s\n' "$(te_sq "$(te_read_setting global bluetooth_on)")"
  } > "$RUN_DIR/restore.env"
}

# 手机端模块列表（逗号分隔）里有没有这一项。
te_agent_has() {
  case ",${TE_AGENT_MODULE:-}," in
    *",$1,"*) return 0 ;;
  esac
  return 1
}

# wifi_on / bluetooth_on：1 开，2 飞行模式下仍开；其余按关处理。
te_radio_is_on() {
  case $(te_read_setting global "$1") in
    1|2) return 0 ;;
  esac
  return 1
}

# 最多等 $3 秒，直到开关状态符合 $2（on/off）。
te_wait_radio() {
  local key=$1
  local want=$2
  local left=$3
  while [ "$left" -gt 0 ]; do
    if [ "$want" = on ] && te_radio_is_on "$key"; then
      return 0
    fi
    if [ "$want" = off ] && ! te_radio_is_on "$key"; then
      return 0
    fi
    sleep 1
    left=$((left - 1))
  done
  if [ "$want" = on ]; then
    te_radio_is_on "$key"
  else
    ! te_radio_is_on "$key"
  fi
}

# 选了 Wi-Fi / 蓝牙模块而开关是关的：测试前打开，并在 restore.env 记下，结束时只关掉自己打开的。
te_apply_radios() {
  [ -n "${RUN_DIR:-}" ] && [ -f "$RUN_DIR/restore.env" ] || return 0
  if te_agent_has wifi && ! te_radio_is_on wifi_on; then
    svc wifi enable >/dev/null 2>&1 || true
    printf 'TE_RADIO_WIFI=1\n' >> "$RUN_DIR/restore.env"
    if te_wait_radio wifi_on on 10; then
      te_event radio_on "Wi-Fi 原为关闭，已打开，结束后关闭"
    else
      te_event radio_rejected "Wi-Fi 打开失败，读回 $(te_read_setting global wifi_on)"
    fi
  fi
  if te_agent_has bt && ! te_radio_is_on bluetooth_on; then
    svc bluetooth enable >/dev/null 2>&1 || true
    printf 'TE_RADIO_BT=1\n' >> "$RUN_DIR/restore.env"
    if te_wait_radio bluetooth_on on 10; then
      te_event radio_on "蓝牙原为关闭，已打开，结束后关闭"
    else
      te_event radio_rejected "蓝牙打开失败，读回 $(te_read_setting global bluetooth_on)"
    fi
  fi
}

# 开测 20 秒后看一次 Wi-Fi 有没有连上网络。没连上时延迟和吞吐都测不了，记一条事件说明原因。
te_check_wifi_link() {
  [ "${TE_WIFI_LINK_CHECKED:-0}" = 1 ] && return 0
  te_agent_has wifi || return 0
  [ $(( $(te_uptime_ms) - ${START_UPTIME:-0} )) -ge 20000 ] || return 0
  TE_WIFI_LINK_CHECKED=1
  local st
  st=$(cmd wifi status 2>/dev/null | head -n 8 | tr '\n' ' ')
  case $st in
    *"is disabled"*) te_event wifi_link "Wi-Fi 是关闭的，延迟和吞吐测不了" ;;
    *"not connected"*) te_event wifi_link "Wi-Fi 已打开但没有连上网络，延迟和吞吐测不了（手机里没有可自动连接的已保存网络）" ;;
    *"connected to"*) te_event wifi_link "$(printf '%s' "$st" | sed -n 's/.*\(connected to [^ ]*\).*/\1/p')" ;;
  esac
}

te_restore_radios() {
  if [ "${TE_RADIO_WIFI:-0}" = 1 ]; then
    svc wifi disable >/dev/null 2>&1 || true
    if ! te_wait_radio wifi_on off 10; then
      TE_RESTORE_OK=0
      te_event radio_restore "Wi-Fi 关闭失败，读回 $(te_read_setting global wifi_on)"
    fi
  fi
  if [ "${TE_RADIO_BT:-0}" = 1 ]; then
    svc bluetooth disable >/dev/null 2>&1 || true
    if ! te_wait_radio bluetooth_on off 10; then
      TE_RESTORE_OK=0
      te_event radio_restore "蓝牙关闭失败，读回 $(te_read_setting global bluetooth_on)"
    fi
  fi
}

te_read_setting() {
  settings get "$1" "$2" 2>/dev/null | tr -d '\r' || true
}

# 写入后立刻读回。读回不是目标值时记一次 settings_rejected，之后不再写这一项。
# 插电常亮只保存原值，不写回，也不调用 stayon。
te_try_setting() {
  local flag=$1
  local ns=$2
  local key=$3
  local target=$4
  local rejected got
  eval "rejected=\${$flag:-0}"
  if [ "$rejected" = 1 ]; then
    return 0
  fi
  settings put "$ns" "$key" "$target" >/dev/null 2>&1 || true
  got=$(te_read_setting "$ns" "$key")
  if [ "$got" = "$target" ]; then
    return 0
  fi
  eval "$flag=1"
  te_event settings_rejected "$key 目标 ${target} 读回 ${got}"
  return 1
}

te_apply_keepawake() {
  local target got
  target=${TE_SCREEN_TIMEOUT:-2147483647}
  if [ "${TE_REJECT_TIMEOUT:-0}" != 1 ]; then
    got=$(te_read_setting system screen_off_timeout)
    if [ "$got" != "$target" ]; then
      te_try_setting TE_REJECT_TIMEOUT system screen_off_timeout "$target" || true
    fi
  fi
  if [ "${TE_FIX_BRIGHTNESS:-0}" != 1 ]; then
    return 0
  fi
  if [ "${TE_REJECT_MODE:-0}" != 1 ]; then
    got=$(te_read_setting system screen_brightness_mode)
    if [ "$got" != 0 ]; then
      te_try_setting TE_REJECT_MODE system screen_brightness_mode 0 || true
    fi
  fi
  if [ "${TE_REJECT_BRIGHT:-0}" != 1 ]; then
    got=$(te_read_setting system screen_brightness)
    if [ "$got" != "${TE_BRIGHTNESS:-128}" ]; then
      te_try_setting TE_REJECT_BRIGHT system screen_brightness "${TE_BRIGHTNESS:-128}" || true
    fi
  fi
}

te_restore_key() {
  local ns=$1
  local key=$2
  local orig=$3
  local got
  if [ -z "$orig" ] || [ "$orig" = "null" ]; then
    settings delete "$ns" "$key" >/dev/null 2>&1 || true
    got=$(te_read_setting "$ns" "$key")
    if [ -n "$got" ] && [ "$got" != "null" ]; then
      TE_RESTORE_OK=0
    fi
    return 0
  fi
  settings put "$ns" "$key" "$orig" >/dev/null 2>&1 || true
  got=$(te_read_setting "$ns" "$key")
  if [ "$got" != "$orig" ]; then
    TE_RESTORE_OK=0
  fi
}

te_restore_settings() {
  TE_RESTORE_OK=0
  [ -n "${RUN_DIR:-}" ] && [ -f "$RUN_DIR/restore.env" ] || return 0
  # shellcheck disable=SC1090
  . "$RUN_DIR/restore.env"
  TE_RESTORE_OK=1
  te_restore_key system screen_off_timeout "${TE_ORIG_SCREEN_OFF_TIMEOUT:-}"
  if [ "${TE_FIX_BRIGHTNESS:-0}" = 1 ]; then
    te_restore_key system screen_brightness_mode "${TE_ORIG_BRIGHTNESS_MODE:-}"
    te_restore_key system screen_brightness "${TE_ORIG_BRIGHTNESS:-}"
  fi
  if [ "${TE_TOUCH_VOLUME:-0}" = 1 ] && [ -n "${TE_ORIG_VOLUME:-}" ] && [ "${TE_ORIG_VOLUME:-}" != "null" ]; then
    cmd media_session volume --stream 3 --set "$TE_ORIG_VOLUME" >/dev/null 2>&1 || true
  fi
  te_restore_radios
  if [ "$TE_RESTORE_OK" = 1 ]; then
    te_event settings_restore "读回与原值一致"
  else
    te_event settings_restore "读回与原值不一致"
  fi
}

te_check_keepawake() {
  te_apply_keepawake
}

te_format_sample() {
  awk '
    function trim(s) { gsub(/^[[:space:]]+|[[:space:]]+$/, "", s); return s }
    function bigger(old, val) { if (old == "" || val + 0 > old + 0) return val; return old }
    function remember(mode, type, val,    slot) {
      if (val == "") return
      if (mode == "hal") {
        hal_seen = 1
        if (type == 0) hal_cpu = bigger(hal_cpu, val)
        else if (type == 1) hal_gpu = bigger(hal_gpu, val)
        else if (type == 3) hal_skin = bigger(hal_skin, val)
      } else if (mode == "cache") {
        if (type == 0) cache_cpu = bigger(cache_cpu, val)
        else if (type == 1) cache_gpu = bigger(cache_gpu, val)
        else if (type == 3) cache_skin = bigger(cache_skin, val)
      }
    }
    BEGIN { sec = ""; mode = "" }
    {
      sub(/\r$/, "")
      if ($0 ~ /^@@/) {
        sec = substr($0, 3)
        gsub(/[[:space:]]/, "", sec)
        next
      }
      if (sec == "UP") { up = $1; next }
      if (sec == "EP") { ep = $1; next }
      if (sec == "STAT" && $1 == "cpu") {
        n = NF
        if (n > 9) n = 9
        sum = 0
        for (i = 2; i <= n; i++) sum += $i
        idle = $5 + 0
        if (NF >= 6) idle += $6
        cpu_total = sprintf("%.0f", sum)
        cpu_idle = sprintf("%.0f", idle)
        next
      }
      if (sec == "MEM") {
        key = $1
        gsub(":", "", key)
        if (key == "MemTotal") memt = $2
        else if (key == "MemAvailable") mema = $2
        else if (key == "SwapFree") swap = $2
        next
      }
      if (sec == "BAT") {
        line = $0
        split(line, parts, ":")
        key = trim(parts[1])
        val = trim(parts[2])
        if (key == "level") level = val
        else if (key == "scale") scale = val
        else if (key == "temperature") temp = val
        else if (key == "voltage") voltage = val
        else if (key == "status") status = val
        else if (key ~ /powered$/) {
          if (val == "true") plugged = 1
          else if (plugged == "") plugged = 0
        }
        next
      }
      if (sec == "CUR") {
        if ($1 ~ /^-?[0-9]+$/) current = $1
        next
      }
      if (sec == "THERM") {
        if ($0 ~ /^Thermal Status:/) { thermal = $NF; next }
        if ($0 ~ /^Current temperatures from HAL/) { mode = "hal"; next }
        if ($0 ~ /^Cached temperatures/) { mode = "cache"; next }
        if ($0 ~ /^Current cooling/ || $0 ~ /^HAL Ready/ || $0 ~ /^Temperature static/) { mode = ""; next }
        if (mode != "" && index($0, "mValue=") > 0) {
          v = ""
          t = ""
          if (match($0, /mValue=-?[0-9.]+/)) v = substr($0, RSTART + 7, RLENGTH - 7)
          if (match($0, /mType=-?[0-9]+/)) t = substr($0, RSTART + 6, RLENGTH - 6)
          remember(mode, t + 0, v)
        }
        next
      }
      if (sec == "FREQ" && $1 ~ /^policy/ && $2 ~ /^[0-9]+$/ && $3 ~ /^[0-9]+$/ && $4 ~ /^[0-9]+$/) {
        item = $1 ":" $2 ":" $3 ":" $4
        if (freqs == "") freqs = item
        else freqs = freqs ";" item
      }
    }
    END {
      if (scale != "" && scale + 0 > 0 && scale + 0 != 100 && level != "") {
        level = sprintf("%.0f", int(level * 100 / scale + 0.5))
      }
      if (status == 2 || status == 5) plugged = 1
      if (hal_seen) { skin = hal_skin; cpu = hal_cpu; gpu = hal_gpu }
      else { skin = cache_skin; cpu = cache_cpu; gpu = cache_gpu }
      printf "%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s\n", up, ep, cpu_total, cpu_idle, memt, mema, swap, level, temp, plugged, voltage, current, thermal, skin, cpu, gpu, freqs
    }
  '
}

te_sample_line() {
  {
    printf '@@UP\n'
    awk '{ printf "%d\n", $1 * 1000 }' /proc/uptime
    printf '@@EP\n'
    date +%s
    if [ "${TE_SAMPLE_CPU:-1}" = 1 ]; then
      printf '@@STAT\n'
      head -n 1 /proc/stat
      printf '@@FREQ\n'
      for p in /sys/devices/system/cpu/cpufreq/policy*; do
        [ -d "$p" ] || continue
        name=${p##*/}
        cur=$(cat "$p/scaling_cur_freq" 2>/dev/null || true)
        max=$(cat "$p/scaling_max_freq" 2>/dev/null || true)
        hw=$(cat "$p/cpuinfo_max_freq" 2>/dev/null || true)
        printf '%s %s %s %s\n' "$name" "$cur" "$max" "$hw"
      done
    fi
    if [ "${TE_SAMPLE_MEM:-1}" = 1 ]; then
      printf '@@MEM\n'
      grep -E '^(MemTotal|MemAvailable|SwapFree):' /proc/meminfo 2>/dev/null || true
    fi
    printf '@@BAT\n'
    if [ "${TE_SAMPLE_TEMP:-1}" = 1 ]; then
      timeout 8 dumpsys battery 2>/dev/null | grep -E '^ +(level|scale|temperature|AC powered|USB powered|Wireless powered|Dock powered|status|voltage):' || true
    else
      timeout 8 dumpsys battery 2>/dev/null | grep -E '^ +(level|scale|AC powered|USB powered|Wireless powered|Dock powered|status|voltage):' || true
    fi
    printf '@@CUR\n'
    timeout 2 cat /sys/class/power_supply/battery/current_now 2>/dev/null || true
    if [ "${TE_SAMPLE_TEMP:-1}" = 1 ]; then
      printf '@@THERM\n'
      timeout 8 dumpsys thermalservice 2>/dev/null | sed -n '/^Thermal Status:/p;/^Current temperatures from HAL/,/^Current cooling devices/p;/^Cached temperatures:/,/^HAL Ready:/p' || true
    fi
  } | te_format_sample
}

te_num_ge() {
  case $1 in ''|*[!0-9-]*) return 1 ;; esac
  case $2 in ''|*[!0-9-]*) return 1 ;; esac
  [ "$1" -ge "$2" ]
}

te_num_le() {
  case $1 in ''|*[!0-9-]*) return 1 ;; esac
  case $2 in ''|*[!0-9-]*) return 1 ;; esac
  [ "$1" -le "$2" ]
}

te_consider_sample() {
  local line=$1
  local level temp thermal
  level=$(printf '%s\n' "$line" | awk -F, 'NR==1 { print $8 }')
  temp=$(printf '%s\n' "$line" | awk -F, 'NR==1 { print $9 }')
  thermal=$(printf '%s\n' "$line" | awk -F, 'NR==1 { print $13 }')
  if [ "${TE_GUARD:-1}" = 1 ] && [ "${TE_SAMPLE_TEMP:-1}" = 1 ]; then
    if te_num_ge "$temp" "${TE_GUARD_TEMP_DECI:-500}"; then
      FINAL_STATUS=guard_stopped
      GUARD_REASON='电池温度达到保护阈值'
      FINAL_REASON=$GUARD_REASON
      return 1
    fi
    if te_num_ge "$thermal" "${TE_GUARD_THERMAL:-4}"; then
      FINAL_STATUS=guard_stopped
      GUARD_REASON='热状态达到保护阈值'
      FINAL_REASON=$GUARD_REASON
      return 1
    fi
  fi
  if [ -n "${TE_END_BATTERY:-}" ] && te_num_le "$level" "$TE_END_BATTERY"; then
    FINAL_STATUS=stopped
    FINAL_REASON='电量达到提前结束条件'
    GUARD_REASON=
    return 1
  fi
  if [ "${TE_GUARD:-1}" = 1 ] && te_num_le "$level" "${TE_GUARD_BATTERY:-5}"; then
    FINAL_STATUS=guard_stopped
    GUARD_REASON='电量达到保护阈值'
    FINAL_REASON=$GUARD_REASON
    return 1
  fi
  return 0
}

te_write_state() {
  local status=$1
  local reason=$2
  local guard=$3
  local now elapsed tmp safe_event safe_reason safe_guard
  now=$(te_uptime_ms)
  elapsed=$((now - ${START_UPTIME:-now}))
  if [ "$elapsed" -lt 0 ]; then
    elapsed=0
  fi
  safe_event=$(printf '%s' "${LAST_EVENT:-}" | tr -d '"\\')
  safe_reason=$(printf '%s' "$reason" | tr -d '"\\')
  safe_guard=$(printf '%s' "$guard" | tr -d '"\\')
  tmp=$RUN_DIR/state.json.tmp
  cat > "$tmp" <<EOF
{
  "runId": "${TE_RUN_ID:-}",
  "type": "${TE_TYPE:-}",
  "runnerVersion": "${TE_RUNNER_VERSION:-}",
  "status": "$status",
  "startUptimeMs": ${START_UPTIME:-0},
  "elapsedMs": $elapsed,
  "durationMs": ${TE_DURATION_MS:-0},
  "bootId": "${BOOT_ID:-}",
  "heartbeatUptimeMs": $now,
  "heartbeatEpoch": $(date +%s),
  "sampleRows": ${SAMPLE_ROWS:-0},
  "loadRows": ${LOAD_ROWS:-0},
  "eventRows": ${EVENT_ROWS:-0},
  "lastEvent": "$safe_event",
  "guardReason": "$safe_guard",
  "exitReason": "$safe_reason"
}
EOF
  mv "$tmp" "$RUN_DIR/state.json"
}

te_write_result() {
  local status=$1
  local reason=$2
  local guard=$3
  local ended now elapsed tmp
  ended=$(date '+%Y-%m-%d %H:%M:%S')
  now=$(te_uptime_ms)
  elapsed=$((now - ${START_UPTIME:-now}))
  if [ "$elapsed" -lt 0 ]; then
    elapsed=0
  fi
  tmp=$RUN_DIR/result.json.tmp
  cat > "$tmp" <<EOF
{
  "runId": "${TE_RUN_ID:-}",
  "status": "$status",
  "exitReason": "$reason",
  "guardReason": "$guard",
  "startedLocal": "${START_LOCAL:-}",
  "endedLocal": "$ended",
  "elapsedMs": $elapsed,
  "bootId": "${BOOT_ID:-}"
}
EOF
  mv "$tmp" "$RUN_DIR/result.json"
}

te_copy_dropbox() {
  [ -n "${START_LOCAL:-}" ] || return 0
  timeout 20 dumpsys dropbox 2>/dev/null | awk -v start="$START_LOCAL" '
    $0 ~ /^[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9] [0-9][0-9]:[0-9][0-9]:[0-9][0-9] / {
      ts = substr($0, 1, 19)
      if (ts >= start) print
    }
  ' > "$RUN_DIR/dropbox.txt" || true
}

te_pull() {
  local file=$1
  local offset=$2
  local size flag raw raw_size max=262144 emitted dir byte nl keep
  case $offset in
    ''|*[!0-9]*)
      printf 'TE_PULL 0 0 bad_offset\n'
      return 0
      ;;
  esac
  if [ ! -f "$file" ]; then
    printf 'TE_PULL 0 0 missing\n'
    return 0
  fi
  size=$(wc -c < "$file" | tr -d '[:space:]')
  flag=ok
  if [ "$size" -lt "$offset" ]; then
    flag=truncated
    offset=0
  fi
  if [ "$size" -eq "$offset" ]; then
    printf 'TE_PULL %s 0 %s\n' "$size" "$flag"
    return 0
  fi
  dir=$(dirname "$file")
  raw=$dir/.pull.raw.$$
  byte=$dir/.pull.byte.$$
  nl=$dir/.pull.nl.$$
  keep=$dir/.pull.keep.$$
  rm -f "$raw" "$byte" "$nl" "$keep"
  tail -c +$((offset + 1)) "$file" > "$raw"
  raw_size=$(wc -c < "$raw" | tr -d '[:space:]')
  if [ "$raw_size" -gt "$max" ]; then
    head -c "$max" "$raw" > "$raw.cap"
    mv "$raw.cap" "$raw"
    raw_size=$max
  fi
  if [ "$raw_size" -eq 0 ]; then
    printf 'TE_PULL %s 0 %s\n' "$size" "$flag"
    rm -f "$raw"
    return 0
  fi
  printf '\n' > "$nl"
  dd if="$raw" bs=1 skip=$((raw_size - 1)) count=1 of="$byte" 2>/dev/null || true
  if cmp -s "$byte" "$nl"; then
    emitted=$raw_size
    cp "$raw" "$keep"
  else
    emitted=$(LC_ALL=C awk '{ if (NR > 1) t += length(prev) + 1; prev = $0 } END { print t + 0 }' "$raw")
    if [ "$emitted" -gt 0 ]; then
      head -c "$emitted" "$raw" > "$keep"
    fi
  fi
  printf 'TE_PULL %s %s %s\n' "$size" "$emitted" "$flag"
  if [ "$emitted" -gt 0 ]; then
    LC_ALL=C od -An -tx1 "$keep" | tr -d '[:space:]'
    printf '\n'
  fi
  rm -f "$raw" "$byte" "$nl" "$keep" "$raw.cap"
}

if [ "${TE_COMMON_SOURCED:-0}" != 1 ]; then
  case "${1:-}" in
    sample) te_format_sample ;;
    pull) te_pull "$2" "$3" ;;
    *)
      echo "usage: common.sh sample | pull <file> <offset>" >&2
      exit 2
      ;;
  esac
fi
