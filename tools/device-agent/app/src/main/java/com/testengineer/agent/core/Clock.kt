package com.testengineer.agent.core

import android.os.SystemClock
import java.io.File

/** 时间基准：elapsedRealtime 和 /proc/uptime 都是开机以来的时间（含休眠），用于和运行器对齐。 */
object Clock {
    fun elapsed(): Long = SystemClock.elapsedRealtime()

    fun elapsedNanos(): Long = SystemClock.elapsedRealtimeNanos()

    /** 读 /proc/uptime，读不到返回 -1。 */
    fun uptimeMs(): Long = try {
        val first = File("/proc/uptime").readText().trim().split(' ').first()
        (first.toDouble() * 1000.0).toLong()
    } catch (_: Exception) {
        -1L
    }
}
