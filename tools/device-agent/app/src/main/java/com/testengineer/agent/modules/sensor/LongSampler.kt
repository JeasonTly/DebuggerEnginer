package com.testengineer.agent.modules.sensor

import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.Stats
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

/**
 * 传感器长时采样：每个传感器每秒统计一次实际采样率、间隔抖动、断档、读数卡住、异常值。
 * 默认只保存每秒统计，save_raw=true 时按小时分文件保存原始数据，只保留最近 raw_keep 个。
 */
class LongSampler(private val run: AgentRun, private val sm: SensorManager) : SensorEventListener {
    private inner class Track(val sensor: Sensor, val key: String, val nominalUs: Long) {
        val csv = CsvLog(run.files, "sensors/$key.csv", listOf("elapsed_ms", "events", "rate_hz", "int_p50_ms", "int_p99_ms", "gaps", "gap_max_ms", "stuck", "invalid"))
        val intervals = ArrayList<Double>()
        var lastNs = 0L
        var events = 0L
        var gaps = 0
        var gapMax = 0.0
        var invalid = 0
        var last: FloatArray? = null
        var changedThisSec = false
        var secEvents = 0
        // 累计
        var totalEvents = 0L
        var totalGaps = 0L
        var totalGapMs = 0.0
        var stuckSeconds = 0L
        var totalInvalid = 0L
        var rateSum = 0.0
        var seconds = 0L
        var rawHour = -1L
        var raw: com.testengineer.agent.core.RunFiles.Appender? = null
    }

    private val tracks = HashMap<Sensor, Track>()
    private lateinit var load: CsvLog
    private val saveRaw = run.plan.bool("save_raw", false)
    private val rawKeep = run.plan.int("raw_keep", 24).coerceAtLeast(1)
    private val startMs = com.testengineer.agent.core.Clock.elapsed()

    fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "sensors", "events", "gaps", "stuck_sensors", "invalid"))
        val wantTypes = run.plan.intList("types")
        val rate = run.plan.str("rate", "normal")
        val chosen = sm.getSensorList(Sensor.TYPE_ALL).filter { s ->
            if (wantTypes.isNotEmpty()) s.type in wantTypes && !s.isWakeUpSensor
            else s.reportingMode == Sensor.REPORTING_MODE_CONTINUOUS && !s.isWakeUpSensor
        }
        for (s in chosen) {
            val (delay, requestedUs) = delayFor(rate, s)
            // 传感器给不了比 minDelay 更快的速率，标称间隔取两者中较大的。
            val nominalUs = maxOf(requestedUs, s.minDelay.toLong())
            val key = SensorInventory.key(s)
            val ok = sm.registerListener(this, s, delay, run.worker)
            run.events.log(if (ok) "sensor_register" else "sensor_register_failed", "$key nominal_us=$nominalUs")
            if (ok) tracks[s] = Track(s, key, nominalUs)
        }
        run.setCounter("sensors", tracks.size)
    }

    fun stop() {
        sm.unregisterListener(this)
        tracks.values.forEach { it.raw?.close() }
    }

    private fun delayFor(rate: String, s: Sensor): Pair<Int, Long> = when (rate) {
        "fastest" -> SensorManager.SENSOR_DELAY_FASTEST to s.minDelay.toLong().coerceAtLeast(1000)
        "game" -> SensorManager.SENSOR_DELAY_GAME to 20_000L
        "ui" -> SensorManager.SENSOR_DELAY_UI to 66_667L
        "normal" -> SensorManager.SENSOR_DELAY_NORMAL to 200_000L
        else -> {
            val us = rate.toIntOrNull()?.coerceAtLeast(s.minDelay.coerceAtLeast(1000)) ?: 200_000
            us to us.toLong()
        }
    }

    override fun onSensorChanged(e: SensorEvent) {
        val t = tracks[e.sensor] ?: return
        if (t.lastNs != 0L) {
            val dMs = (e.timestamp - t.lastNs) / 1e6
            if (dMs >= 0) {
                t.intervals.add(dMs)
                if (dMs > t.nominalUs / 1000.0 * 5) {
                    t.gaps++
                    t.totalGapMs += dMs
                    if (dMs > t.gapMax) t.gapMax = dMs
                }
            }
        }
        t.lastNs = e.timestamp
        t.events++
        t.secEvents++
        val range = e.sensor.maximumRange
        var bad = false
        for (i in 0 until minOf(e.values.size, 3)) {
            val v = e.values[i]
            if (v.isNaN() || v.isInfinite() || (range > 0 && checksRange(e.sensor.type) && abs(v) > range * 1.5f)) bad = true
        }
        if (bad) t.invalid++
        val prev = t.last
        if (prev == null || !prev.contentEquals(e.values)) t.changedThisSec = true
        t.last = e.values.clone()
        if (saveRaw) writeRaw(t, e)
    }

    /** 只有本身带噪声、读数应该一直在跳的传感器才判"卡住"（温度、光线等本来就可能长时间不变）。 */
    private fun noisy(type: Int) = type == Sensor.TYPE_ACCELEROMETER || type == Sensor.TYPE_GYROSCOPE || type == Sensor.TYPE_MAGNETIC_FIELD ||
        type == Sensor.TYPE_ACCELEROMETER_UNCALIBRATED || type == Sensor.TYPE_GYROSCOPE_UNCALIBRATED || type == Sensor.TYPE_MAGNETIC_FIELD_UNCALIBRATED ||
        type == Sensor.TYPE_PRESSURE

    private fun checksRange(type: Int) = type == Sensor.TYPE_ACCELEROMETER || type == Sensor.TYPE_GYROSCOPE || type == Sensor.TYPE_MAGNETIC_FIELD

    private fun writeRaw(t: Track, e: SensorEvent) {
        val hour = (com.testengineer.agent.core.Clock.elapsed() - startMs) / 3_600_000L
        if (hour != t.rawHour) {
            t.raw?.close()
            t.rawHour = hour
            run.files.keepLatest("sensors/raw", t.key + "-", rawKeep - 1)
            t.raw = run.files.appender("sensors/raw/${t.key}-${"%03d".format(hour)}.csv")
        }
        val sb = StringBuilder().append(e.timestamp).append(',').append(e.accuracy)
        for (v in e.values) sb.append(',').append(v)
        t.raw?.line(sb.toString())
    }

    override fun onAccuracyChanged(sensor: Sensor, accuracy: Int) {
        tracks[sensor]?.let { run.events.log("sensor_accuracy", "${it.key} $accuracy") }
    }

    /** 每秒调用一次。 */
    fun tick(now: Long) {
        var events = 0L
        var gaps = 0
        var stuck = 0
        var invalid = 0
        val anyChanged = tracks.values.count { it.changedThisSec && it.secEvents > 0 }
        for (t in tracks.values) {
            val arr = t.intervals.toDoubleArray()
            // 卡住：这一秒有 2 个以上事件但读数完全没变，同时有别的传感器在变。
            val isStuck = t.secEvents >= 2 && !t.changedThisSec && anyChanged > 0 && noisy(t.sensor.type)
            t.csv.row(listOf(now, t.secEvents, t.secEvents.toDouble(), Stats.percentile(arr, 0.5), Stats.percentile(arr, 0.99), t.gaps, t.gapMax, isStuck, t.invalid))
            t.totalEvents += t.secEvents
            t.totalGaps += t.gaps
            if (isStuck) t.stuckSeconds++
            t.totalInvalid += t.invalid
            t.rateSum += t.secEvents
            t.seconds++
            events += t.secEvents
            gaps += t.gaps
            invalid += t.invalid
            if (isStuck) stuck++
            t.intervals.clear(); t.secEvents = 0; t.gaps = 0; t.gapMax = 0.0; t.invalid = 0; t.changedThisSec = false
            t.csv.flush()
            t.raw?.flush()
        }
        load.row(listOf(now, tracks.size, events, gaps, stuck, invalid))
        load.flush()
        run.count("sensor_events", events)
        run.count("sensor_gaps", gaps.toLong())
        run.setCounter("stuck_sensors", stuck)
    }

    fun result(): JSONArray {
        val arr = JSONArray()
        for (t in tracks.values.sortedBy { it.key }) {
            arr.put(
                JSONObject()
                    .put("key", t.key)
                    .put("type", t.sensor.type)
                    .put("name", t.sensor.name)
                    .put("nominalIntervalUs", t.nominalUs)
                    .put("events", t.totalEvents)
                    .put("meanRateHz", if (t.seconds > 0) t.rateSum / t.seconds else 0.0)
                    .put("gaps", t.totalGaps)
                    .put("gapTotalMs", t.totalGapMs)
                    .put("stuckSeconds", t.stuckSeconds)
                    .put("invalid", t.totalInvalid),
            )
        }
        return arr
    }
}
