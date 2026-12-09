#!/system/bin/sh
# te-watchdog 2
# 运行器每分钟被核对一次。运行器消失且没有 result.json 时，结束残留负载、按 restore.env 恢复设置，
# 把 state.json 写成 failed，exitReason 为「运行器异常退出」。

set -u

RUN_DIR=${1:-}
if [ -z "$RUN_DIR" ] || [ ! -f "$RUN_DIR/plan.env" ]; then
  exit 1
fi

TE_COMMON_SOURCED=1
# shellcheck disable=SC1091
. /data/local/tmp/te/lib/common.sh
# shellcheck disable=SC1090
. "$RUN_DIR/plan.env"
if [ -f /data/local/tmp/te/lib/agent.sh ]; then
  # shellcheck disable=SC1091
  . /data/local/tmp/te/lib/agent.sh
fi

te_write_pid "$RUN_DIR/watchdog.pid" "$$"

te_load_counters() {
  START_UPTIME=$(te_json_get startUptimeMs "$RUN_DIR/state.json")
  [ -n "${START_UPTIME:-}" ] || START_UPTIME=$(te_uptime_ms)
  BOOT_ID=$(te_json_get bootId "$RUN_DIR/state.json")
  SAMPLE_ROWS=$(te_json_get sampleRows "$RUN_DIR/state.json")
  [ -n "${SAMPLE_ROWS:-}" ] || SAMPLE_ROWS=0
  LOAD_ROWS=$(te_json_get loadRows "$RUN_DIR/state.json")
  [ -n "${LOAD_ROWS:-}" ] || LOAD_ROWS=0
  EVENT_ROWS=$(te_json_get eventRows "$RUN_DIR/state.json")
  [ -n "${EVENT_ROWS:-}" ] || EVENT_ROWS=0
  LAST_EVENT=watchdog
}

sleep 60
while true; do
  if [ -f "$RUN_DIR/result.json" ]; then
    exit 0
  fi
  if te_pid_matches "$RUN_DIR/runner.pid"; then
    sleep 60
    continue
  fi
  sleep 2
  if [ -f "$RUN_DIR/result.json" ] || te_pid_matches "$RUN_DIR/runner.pid"; then
    sleep 60
    continue
  fi
  te_load_counters
  te_stop_load
  te_restore_settings
  if [ "${TE_RESTORE_OK:-0}" = 1 ]; then
    reason='运行器异常退出，设置读回与原值一致'
  else
    reason='运行器异常退出，设置读回与原值不一致'
  fi
  te_event watchdog "$reason"
  te_write_state failed "$reason" ""
  te_notify "$(te_type_label) · $reason"
  te_clear_lock
  exit 0
done
