#!/system/bin/sh
# te-mem 1
# 内存压力。由 runner 在 TE_STRESS_MEM=1 时 source。加压进程写 load.pid，退出时由 te_stop_load 结束。

MEM_RESTARTS=0

te_start_mem() {
  if [ -f "$RUN_DIR/load.pid" ] && te_pid_matches "$RUN_DIR/load.pid"; then
    return 0
  fi
  if [ ! -f /data/local/tmp/te/te-device-helper.jar ]; then
    te_event mem "找不到内存加压程序"
    return 0
  fi
  rm -f "$RUN_DIR/load.stop"
  CLASSPATH=/data/local/tmp/te/te-device-helper.jar app_process /system/bin com.testengineer.devicehelper.StressMem \
    --floor-mb "${TE_STRESS_MEM_FLOOR_MB:-768}" \
    --target-percent "${TE_STRESS_MEM_PERCENT:-50}" \
    --oom-adj "${TE_STRESS_MEM_ADJ:-850}" \
    --chunk-mb 64 \
    --stop "$RUN_DIR/load.stop" \
    --out "$RUN_DIR/load.csv" \
    --deadline-ms "${DEADLINE:-0}" \
    </dev/null >>"$RUN_DIR/load.err" 2>&1 &
  te_write_pid "$RUN_DIR/load.pid" "$!"
  sleep 1
  te_pid_matches "$RUN_DIR/load.pid"
  if [ "$?" -ne 0 ]; then
    err=$(tail -n 1 "$RUN_DIR/load.err" 2>/dev/null | tr -d '\r')
    te_event mem "加压没有留住 ${err}"
    return 0
  fi
  te_event mem "内存加压已启动"
}

te_tick_mem() {
  if [ -f "$RUN_DIR/load.stop" ]; then
    return 0
  fi
  if te_pid_matches "$RUN_DIR/load.pid"; then
    return 0
  fi
  if [ "$MEM_RESTARTS" -ge 3 ]; then
    if [ "$MEM_RESTARTS" -lt 100 ]; then
      te_event mem "加压进程被系统回收，不再重启"
      MEM_RESTARTS=100
    fi
    return 0
  fi
  MEM_RESTARTS=$((MEM_RESTARTS + 1))
  te_event mem "加压进程不在，重新启动"
  te_start_mem
}
