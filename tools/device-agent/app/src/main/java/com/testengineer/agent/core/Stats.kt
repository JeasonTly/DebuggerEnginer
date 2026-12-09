package com.testengineer.agent.core

import kotlin.math.abs
import kotlin.math.floor
import kotlin.math.sqrt

/** 均值、方差、最小、最大（Welford）。 */
class RunningStats {
    var n = 0L
        private set
    var mean = 0.0
        private set
    private var m2 = 0.0
    var min = Double.NaN
        private set
    var max = Double.NaN
        private set

    fun add(x: Double) {
        if (x.isNaN()) return
        n++
        val d = x - mean
        mean += d / n
        m2 += d * (x - mean)
        if (min.isNaN() || x < min) min = x
        if (max.isNaN() || x > max) max = x
    }

    val variance: Double get() = if (n > 1) m2 / (n - 1) else 0.0
    val std: Double get() = sqrt(variance)
    val meanOrNaN: Double get() = if (n > 0) mean else Double.NaN

    fun reset() {
        n = 0; mean = 0.0; m2 = 0.0; min = Double.NaN; max = Double.NaN
    }

    fun toMap(prefix: String = ""): Map<String, Any?> = linkedMapOf(
        "${prefix}mean" to meanOrNaN, "${prefix}std" to (if (n > 1) std else Double.NaN),
        "${prefix}min" to min, "${prefix}max" to max, "${prefix}n" to n,
    )
}

object Stats {
    /** 线性插值分位数，q 取 0..1；空数组返回 NaN。 */
    fun percentile(values: DoubleArray, q: Double): Double {
        if (values.isEmpty()) return Double.NaN
        val sorted = values.sortedArray()
        val pos = q.coerceIn(0.0, 1.0) * (sorted.size - 1)
        val lo = floor(pos).toInt()
        val hi = (lo + 1).coerceAtMost(sorted.size - 1)
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo)
    }

    fun percentile(values: List<Double>, q: Double): Double = percentile(values.toDoubleArray(), q)

    fun median(values: List<Double>): Double = percentile(values, 0.5)

    fun mean(values: List<Double>): Double = if (values.isEmpty()) Double.NaN else values.sum() / values.size

    /** 中位数绝对偏差。 */
    fun mad(values: List<Double>): Double {
        val m = median(values)
        return median(values.map { abs(it - m) })
    }

    /** 变异系数（std / |mean|），mean 为 0 时返回 NaN。 */
    fun cv(values: List<Double>): Double {
        if (values.size < 2) return Double.NaN
        val rs = RunningStats().also { s -> values.forEach { s.add(it) } }
        return if (rs.mean == 0.0) Double.NaN else rs.std / abs(rs.mean)
    }
}

/** 定长时间窗：只保留最近 windowMs 内的样本。 */
class TimeWindow(private val windowMs: Long) {
    private val times = ArrayDeque<Long>()
    private val values = ArrayDeque<Double>()

    fun add(t: Long, v: Double) {
        times.addLast(t)
        values.addLast(v)
        while (times.isNotEmpty() && t - times.first() > windowMs) {
            times.removeFirst()
            values.removeFirst()
        }
    }

    fun clear() {
        times.clear(); values.clear()
    }

    val size: Int get() = values.size
    fun spanMs(): Long = if (times.size < 2) 0 else times.last() - times.first()
    fun max(): Double = values.maxOrNull() ?: Double.NaN
    fun min(): Double = values.minOrNull() ?: Double.NaN
    fun std(): Double = RunningStats().also { s -> values.forEach { s.add(it) } }.std
    fun mean(): Double = if (values.isEmpty()) Double.NaN else values.sum() / values.size
    fun list(): List<Double> = values.toList()
}
