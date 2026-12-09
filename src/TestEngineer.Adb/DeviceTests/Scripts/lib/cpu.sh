#!/system/bin/sh
# te-cpu 1
# CPU 压力。由 runner 在 TE_STRESS_CPU=1 时 source。加压进程写 cpu.pid，退出时由 te_stop_load 结束。

CPU_RESTARTS=0

te_start_cpu() {
  if [ -f "$RUN_DIR/cpu.pid" ] && te_pid_matches "$RUN_DIR/cpu.pid"; then
    return 0
  fi
  if [ ! -f /data/local/tmp/te/te-device-helper.jar ]; then
    te_event cpu "找不到 CPU 加压程序"
    return 0
  fi
  CLASSPATH=/data/local/tmp/te/te-device-helper.jar app_process /system/bin com.testengineer.devicehelper.StressCpu \
    --threads "${TE_STRESS_CPU_THREADS:-0}" \
    --duty "${TE_STRESS_CPU_DUTY:-100}" \
    --stop "$RUN_DIR/load.stop" \
    --out "$RUN_DIR/cpu-load.csv" \
    --deadline-ms "${DEADLINE:-0}" \
    </dev/null >>"$RUN_DIR/cpu.err" 2>&1 &
  te_write_pid "$RUN_DIR/cpu.pid" "$!"
  sleep 1
  te_pid_matches "$RUN_DIR/cpu.pid"
  if [ "$?" -ne 0 ]; then
    err=$(tail -n 1 "$RUN_DIR/cpu.err" 2>/dev/null | tr -d '\r')
    te_event cpu "CPU 加压没有留住 ${err}"
    return 0
  fi
  te_event cpu "CPU 加压已启动"
}

te_tick_cpu() {
  if [ -f "$RUN_DIR/load.stop" ]; then
    return 0
  fi
  if te_pid_matches "$RUN_DIR/cpu.pid"; then
    return 0
  fi
  if [ "$CPU_RESTARTS" -ge 3 ]; then
    if [ "$CPU_RESTARTS" -lt 100 ]; then
      te_event cpu "CPU 加压进程不在，不再重启"
      CPU_RESTARTS=100
    fi
    return 0
  fi
  CPU_RESTARTS=$((CPU_RESTARTS + 1))
  te_event cpu "CPU 加压进程不在，重新启动"
  te_start_cpu
}
