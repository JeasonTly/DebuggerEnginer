#!/system/bin/sh
# Phone-side module. Sourced by the runner when TE_AGENT_MODULE is set.
# No module name: the three functions return immediately.

agent_dir() {
  printf '/sdcard/Android/media/com.testengineer.agent/runs/%s' "$TE_RUN_ID"
}

agent_start() {
  if [ -z "${TE_AGENT_MODULE:-}" ]; then
    return 0
  fi
  if [ -z "${DEADLINE:-}" ]; then
    te_event agent "no-deadline"
    return 0
  fi
  am force-stop com.testengineer.agent >/dev/null 2>&1 || true
  if [ -n "${TE_AGENT_MODULES_B64:-}" ]; then
    out=$(am start -n com.testengineer.agent/.LaunchActivity --es run_id "$TE_RUN_ID" --es module "$TE_AGENT_MODULE" --es modules_b64 "$TE_AGENT_MODULES_B64" --es plan_b64 "$TE_AGENT_PLAN_B64" --el deadline_elapsed_ms "$DEADLINE" --es lang "${TE_AGENT_LANG:-zh}" 2>&1 | tr '\n' ' ' | tr -d '"')
  else
    out=$(am start -n com.testengineer.agent/.LaunchActivity --es run_id "$TE_RUN_ID" --es module "$TE_AGENT_MODULE" --es plan_b64 "$TE_AGENT_PLAN_B64" --el deadline_elapsed_ms "$DEADLINE" --es lang "${TE_AGENT_LANG:-zh}" 2>&1 | tr '\n' ' ' | tr -d '"')
  fi
  AGENT_STARTED_UP=$(te_uptime_ms)
  te_event agent_start "${TE_AGENT_MODULE} ${out}"
}

agent_mirror() {
  src=$(agent_dir)
  if [ ! -d "$src" ] || [ -z "${RUN_DIR:-}" ]; then
    return 0
  fi
  for name in agent-result.json agent-events.log agent-load.csv agent-state.json; do
    if [ -f "$src/$name" ]; then
      cp -f "$src/$name" "$RUN_DIR/$name" 2>/dev/null || true
    fi
  done
  for srcfile in "$src"/agent-load-*.csv; do
    if [ -f "$srcfile" ]; then
      cp -f "$srcfile" "$RUN_DIR/$(basename "$srcfile")" 2>/dev/null || true
    fi
  done
  for name in wifi-scan.csv wifi-aps.csv wifi-latency.csv wifi-throughput.csv gnss-status.csv gnss-ttff.csv bt-scan.csv bt-devices.csv camera-stress.csv; do
    if [ -f "$src/$name" ]; then
      cp -f "$src/$name" "$RUN_DIR/$name" 2>/dev/null || true
    fi
  done
  if [ -f "$src/rec/segments.csv" ]; then
    cp -f "$src/rec/segments.csv" "$RUN_DIR/camcorder-segments.csv" 2>/dev/null || true
  fi
}

agent_tick() {
  if [ -z "${TE_AGENT_MODULE:-}" ]; then
    return 0
  fi
  src=$(agent_dir)
  if [ -f "$src/agent-result.json" ]; then
    agent_mirror
    return 0
  fi
  now=$(te_uptime_ms)
  limit=$((${TE_INTERVAL:-5} * 3000))
  if [ "$limit" -lt 15000 ]; then
    limit=15000
  fi
  if [ -n "${AGENT_STARTED_UP:-}" ]; then
    age=$((now - AGENT_STARTED_UP))
    if [ "$age" -lt "$limit" ]; then
      agent_mirror
      return 0
    fi
  fi
  hb=$(te_json_get heartbeatElapsedMs "$src/agent-state.json")
  stale=0
  if [ -z "$hb" ]; then
    stale=1
  else
    gap=$((now - hb))
    if [ "$gap" -gt "$limit" ]; then
      stale=1
    fi
  fi
  if [ "$stale" = 1 ]; then
    if [ "${AGENT_RESTARTS:-0}" -ge 5 ]; then
      if [ "${AGENT_RESTART_STOPPED:-0}" != 1 ]; then
        AGENT_RESTART_STOPPED=1
        te_event agent_restart_stop "restart-cap"
      fi
      agent_mirror
      return 0
    fi
    AGENT_RESTARTS=$((${AGENT_RESTARTS:-0} + 1))
    reason=$(dumpsys activity exit-info com.testengineer.agent 2>/dev/null | head -n 2 | tr '\n' ' ' | tr -d '"' | head -c 160)
    te_event agent_restart "${AGENT_RESTARTS} ${reason}"
    agent_start
  fi
  agent_mirror
}

agent_stop() {
  if [ -z "${TE_AGENT_MODULE:-}" ]; then
    return 0
  fi
  am broadcast -n com.testengineer.agent/.CommandReceiver -a com.testengineer.agent.CMD --es run_id "$TE_RUN_ID" --es cmd stop >/dev/null 2>&1 || true
  src=$(agent_dir)
  if [ -d "$src" ]; then
    printf '1\n' > "$src/stop"
  fi
  sleep 2
  agent_mirror
  am force-stop com.testengineer.agent >/dev/null 2>&1 || true
}
