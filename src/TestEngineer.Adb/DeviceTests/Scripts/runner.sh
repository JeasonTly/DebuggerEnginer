#!/system/bin/sh
# te-runner 9
# 整机测试运行器。setsid nohup 拉起，父进程应为 1。计时用 /proc/uptime。
# 阶段 1 的类型是 sample（仅采样），没有加压进程。负载以后由 lib/<类型>.sh 的 te_tick_load 接入，
# 启动时必须带上截止 uptime 和 stop 文件，避免运行器消失后一直烧机。

set -u

TE_ROOT=/data/local/tmp/te
RUN_DIR=${1:-}
if [ -z "$RUN_DIR" ] || [ ! -f "$RUN_DIR/plan.env" ]; then
  echo "找不到 plan.env" >&2
  exit 1
fi

TE_COMMON_SOURCED=1
# shellcheck disable=SC1091
. "$TE_ROOT/lib/common.sh"
# shellcheck disable=SC1090
. "$RUN_DIR/plan.env"

if [ -z "${TE_RUN_ID:-}" ]; then
  echo "plan.env 缺少 TE_RUN_ID" >&2
  exit 1
fi

mkdir -p "$TE_ROOT/runs" "$RUN_DIR" || {
  echo "无法创建测试目录" >&2
  exit 1
}

lock=$TE_ROOT/runs/active
if [ -f "$lock" ]; then
  old_id=$(awk 'NR==1 { print $1 }' "$lock")
  old_pid=$(awk 'NR==1 { print $2 }' "$lock")
  old_start=$(awk 'NR==1 { print $3 }' "$lock")
  if [ -n "$old_pid" ] && [ -d "/proc/$old_pid" ]; then
    now_start=$(te_starttime "$old_pid")
    if [ "$now_start" = "$old_start" ]; then
      echo "已有整机测试在运行：$old_id" >&2
      exit 1
    fi
  fi
  rm -f "$lock"
fi

te_write_pid "$RUN_DIR/runner.pid" "$$"
read -r _self_pid _self_start _rest < "$RUN_DIR/runner.pid"
printf '%s %s %s\n' "$TE_RUN_ID" "$$" "$_self_start" > "$lock"

BOOT_ID=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null | tr -d '\r' || true)
START_UPTIME=$(te_uptime_ms)
START_LOCAL=$(date '+%Y-%m-%d %H:%M:%S')
SAMPLE_ROWS=0
LOAD_ROWS=0
EVENT_ROWS=0
LAST_EVENT=
GUARD_REASON=
FINAL_STATUS=completed
FINAL_REASON='到达设定时长'
TE_FINISHING=0
TE_APPLIED=0
TE_REJECT_TIMEOUT=0
TE_REJECT_MODE=0
TE_REJECT_BRIGHT=0
TE_RESTORE_OK=0
DEADLINE=$((START_UPTIME + ${TE_DURATION_MS:-0}))

if [ "${TE_INTERVAL:-5}" -lt 1 ]; then
  TE_INTERVAL=1
fi

setsid nohup sh "$TE_ROOT/watchdog.sh" "$RUN_DIR" </dev/null >/dev/null 2>&1 &

te_finish() {
  if [ "$TE_FINISHING" = 1 ]; then
    return 0
  fi
  TE_FINISHING=1
  trap - EXIT INT TERM HUP
  if [ "$TE_APPLIED" != 1 ]; then
    exit 1
  fi
  te_write_state finishing "" ""
  te_stop_load
  te_restore_settings
  te_copy_dropbox
  te_write_result "$FINAL_STATUS" "$FINAL_REASON" "${GUARD_REASON:-}"
  te_write_state "$FINAL_STATUS" "$FINAL_REASON" "${GUARD_REASON:-}"
  te_notify_done "$(( $(te_uptime_ms) - START_UPTIME ))" "$FINAL_STATUS"
  te_clear_lock
  exit 0
}

trap te_finish EXIT INT TERM HUP
TE_APPLIED=1
# 先写成运行中，电脑端 3 秒自检才不会被后面的设置、加压和 am start 拖过时间。
te_event start "runner"
te_write_state running "" ""
te_notify "$(te_type_label) · 已开始 · 共 $(te_hhmm "${TE_DURATION_MS:-0}")"
te_save_settings
te_apply_keepawake
te_apply_radios

if [ ! -s "$RUN_DIR/samples.csv" ]; then
  printf '%s\n' "$TE_SAMPLE_HEADER" > "$RUN_DIR/samples.csv"
fi

if [ -f "$TE_ROOT/lib/${TE_TYPE:-}.sh" ]; then
  # shellcheck disable=SC1090
  . "$TE_ROOT/lib/${TE_TYPE}.sh"
fi

if [ "${TE_STRESS_MEM:-0}" = 1 ]; then
  if [ -f "$TE_ROOT/lib/mem.sh" ]; then
    # shellcheck disable=SC1091
    . "$TE_ROOT/lib/mem.sh"
    te_start_mem || true
  else
    te_event mem "找不到内存加压脚本"
  fi
fi

if [ "${TE_STRESS_CPU:-0}" = 1 ]; then
  if [ -f "$TE_ROOT/lib/cpu.sh" ]; then
    # shellcheck disable=SC1091
    . "$TE_ROOT/lib/cpu.sh"
    te_start_cpu || true
  else
    te_event cpu "找不到 CPU 加压脚本"
  fi
fi

if [ -f "$TE_ROOT/lib/agent.sh" ]; then
  # shellcheck disable=SC1091
  . "$TE_ROOT/lib/agent.sh"
  agent_start || true
elif [ -n "${TE_AGENT_MODULE:-}" ]; then
  te_event agent "找不到手机端脚本"
fi

while true; do
  now=$(te_uptime_ms)
  if [ -f "$RUN_DIR/stop" ]; then
    FINAL_STATUS=stopped
    FINAL_REASON='用户停止'
    exit 0
  fi
  if [ "$now" -ge "$DEADLINE" ]; then
    FINAL_STATUS=completed
    FINAL_REASON='到达设定时长'
    exit 0
  fi

  line=$(te_sample_line || true)
  case $line in
    ''|uptime,*) ;;
    *)
      printf '%s\n' "$line" >> "$RUN_DIR/samples.csv"
      SAMPLE_ROWS=$((SAMPLE_ROWS + 1))
      te_consider_sample "$line"
      if [ "$?" -ne 0 ]; then
        te_event guard "$FINAL_REASON"
        exit 0
      fi
      ;;
  esac

  te_check_keepawake
  te_check_wifi_link
  if command -v te_tick_mem >/dev/null 2>&1; then
    te_tick_mem || true
  fi
  if command -v te_tick_cpu >/dev/null 2>&1; then
    te_tick_cpu || true
  fi
  if command -v agent_tick >/dev/null 2>&1; then
    agent_tick || true
  fi

  te_write_state running "" ""
  sleep "$TE_INTERVAL"
done
