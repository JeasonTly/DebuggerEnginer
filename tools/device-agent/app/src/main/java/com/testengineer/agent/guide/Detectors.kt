package com.testengineer.agent.guide

import com.testengineer.agent.core.TimeWindow
import kotlin.math.abs
import kotlin.math.asin
import kotlin.math.atan2
import kotlin.math.sqrt

const val STANDARD_GRAVITY = 9.80665

/** 手机的六个面朝上：重力方向（加速度计读数）落在哪个轴上。 */
enum class Face(val label: String, val axis: Int, val sign: Int) {
    POS_Z("+Z", 2, 1), NEG_Z("-Z", 2, -1),
    POS_X("+X", 0, 1), NEG_X("-X", 0, -1),
    POS_Y("+Y", 1, 1), NEG_Y("-Y", 1, -1);

    companion object {
        /** 主轴分量超过 0.8 g、另外两轴都小于 0.3 g 时判定朝向，否则返回 null。 */
        fun of(x: Double, y: Double, z: Double): Face? {
            val v = doubleArrayOf(x, y, z)
            val main = (0..2).maxByOrNull { abs(v[it]) } ?: return null
            if (abs(v[main]) < 0.8 * STANDARD_GRAVITY) return null
            if ((0..2).any { it != main && abs(v[it]) > 0.3 * STANDARD_GRAVITY }) return null
            return entries.first { it.axis == main && it.sign == (if (v[main] > 0) 1 else -1) }
        }

        /** 引导顺序：屏幕、背面、左边、右边、顶部、底部。 */
        val guideOrder = listOf(POS_Z, NEG_Z, NEG_X, POS_X, POS_Y, NEG_Y)
    }
}

/**
 * 静止检测：最近 windowMs 内陀螺仪角速度模长的最大值低于阈值，并且窗口已经填满。
 * 也可以只用加速度计（没有陀螺仪的机器）：加速度模长的标准差低于阈值。
 */
class StillnessDetector(
    private val windowMs: Long = 1000,
    private val gyroThreshold: Double = 0.06,
    private val accelStdThreshold: Double = 0.06,
) {
    private val gyro = TimeWindow(windowMs)
    private val accel = TimeWindow(windowMs)
    private var lastGyroT = Long.MIN_VALUE
    private var lastAccelT = Long.MIN_VALUE

    fun addGyro(tMs: Long, x: Double, y: Double, z: Double) {
        gyro.add(tMs, sqrt(x * x + y * y + z * z)); lastGyroT = tMs
    }

    fun addAccel(tMs: Long, x: Double, y: Double, z: Double) {
        accel.add(tMs, sqrt(x * x + y * y + z * z)); lastAccelT = tMs
    }

    fun isStill(nowMs: Long): Boolean {
        val gyroFresh = lastGyroT != Long.MIN_VALUE && nowMs - lastGyroT < 500
        if (gyroFresh) return gyro.spanMs() >= windowMs * 8 / 10 && gyro.max() < gyroThreshold
        val accelFresh = lastAccelT != Long.MIN_VALUE && nowMs - lastAccelT < 500
        return accelFresh && accel.spanMs() >= windowMs * 8 / 10 && accel.std() < accelStdThreshold
    }

    /** 最近的晃动（瞬时值超过阈值的 2.5 倍），用于采集期间"被碰到"。 */
    fun disturbed(): Boolean = gyro.size > 0 && gyro.max() > gyroThreshold * 2.5 || (gyro.size == 0 && accel.size > 3 && accel.std() > accelStdThreshold * 3)

    fun reset() {
        gyro.clear(); accel.clear()
    }
}

/** 陀螺仪某一轴的角度积分，单位度。 */
class RotationIntegrator(private val axis: Int) {
    var angleDeg = 0.0
        private set
    private var lastNs = Long.MIN_VALUE
    var maxGapMs = 0.0
        private set
    var samples = 0
        private set
    private val intervals = ArrayList<Double>()

    fun add(timestampNs: Long, values: FloatArray) {
        if (lastNs != Long.MIN_VALUE) {
            val dt = (timestampNs - lastNs) / 1e9
            if (dt in 0.0..0.5) angleDeg += Math.toDegrees(values[axis] * dt)
            val gapMs = (timestampNs - lastNs) / 1e6
            if (gapMs > maxGapMs) maxGapMs = gapMs
            intervals.add(gapMs)
        }
        lastNs = timestampNs
        samples++
    }

    /** 间隔超过中位数 5 倍的次数（数据断档）。 */
    fun gapCount(): Int {
        if (intervals.size < 5) return 0
        val med = intervals.sorted()[intervals.size / 2]
        return intervals.count { it > med * 5 }
    }

    fun reached(targetDeg: Double = 360.0) = abs(angleDeg) >= targetDeg

    fun reset() {
        angleDeg = 0.0; lastNs = Long.MIN_VALUE; maxGapMs = 0.0; samples = 0; intervals.clear()
    }
}

/** 旋转矢量传感器累计转过的角度：相邻两个姿态四元数之间的夹角之和。 */
class RotationVectorAccumulator {
    var totalDeg = 0.0
        private set
    private var last: DoubleArray? = null

    fun add(values: FloatArray) {
        val q = quaternion(values)
        last?.let { p ->
            val dot = abs(p[0] * q[0] + p[1] * q[1] + p[2] * q[2] + p[3] * q[3]).coerceAtMost(1.0)
            totalDeg += Math.toDegrees(2 * kotlin.math.acos(dot))
        }
        last = q
    }

    fun reset() {
        totalDeg = 0.0; last = null
    }

    companion object {
        /** values = x*sin(θ/2), y*sin(θ/2), z*sin(θ/2), [cos(θ/2)] → (w, x, y, z) */
        fun quaternion(v: FloatArray): DoubleArray {
            val x = v[0].toDouble(); val y = v[1].toDouble(); val z = v[2].toDouble()
            val w = if (v.size >= 4) v[3].toDouble() else sqrt((1 - x * x - y * y - z * z).coerceAtLeast(0.0))
            return doubleArrayOf(w, x, y, z)
        }
    }
}

/**
 * "近 → 远"切换计数（距离传感器）。near 判定：读数小于 nearBelow。
 * 记录每次切换的时间和读数。
 */
class ToggleCounter(private val nearBelow: Double) {
    var cycles = 0
        private set
    private var near: Boolean? = null
    val switchTimes = ArrayList<Long>()
    var nearValue = Double.NaN
        private set
    var farValue = Double.NaN
        private set

    fun add(tMs: Long, value: Double) {
        val isNear = value < nearBelow
        val prev = near
        if (prev != null && prev != isNear) {
            switchTimes.add(tMs)
            if (prev && !isNear) cycles++
        }
        if (isNear) nearValue = value else farValue = value
        near = isNear
    }

    val isNear: Boolean get() = near == true

    fun reset() {
        cycles = 0; near = null; switchTimes.clear(); nearValue = Double.NaN; farValue = Double.NaN
    }
}

/**
 * 光线"暗 → 亮"循环计数。参照亮度取开始时 1 秒的最大值；
 * 低于参照的 25% 判为暗，回到参照的 60% 以上判为亮。记录最暗和最亮的读数和每次变化的时间。
 */
class LightToggleCounter {
    var cycles = 0
        private set
    var minLux = Double.NaN
        private set
    var maxLux = Double.NaN
        private set
    private var reference = Double.NaN
    private var refUntil = Long.MIN_VALUE
    private var dark = false
    private var darkSince = 0L
    val responseMs = ArrayList<Long>()

    fun add(tMs: Long, lux: Double) {
        if (refUntil == Long.MIN_VALUE) refUntil = tMs + 1000
        if (minLux.isNaN() || lux < minLux) minLux = lux
        if (maxLux.isNaN() || lux > maxLux) maxLux = lux
        if (tMs <= refUntil) {
            if (reference.isNaN() || lux > reference) reference = lux
            return
        }
        val ref = reference.coerceAtLeast(5.0)
        if (!dark && lux < ref * 0.25) {
            dark = true
            darkSince = tMs
        } else if (dark && lux > ref * 0.6) {
            dark = false
            cycles++
            responseMs.add(tMs - darkSince)
        }
    }

    val isDark: Boolean get() = dark

    fun reset() {
        cycles = 0; minLux = Double.NaN; maxLux = Double.NaN; reference = Double.NaN; refUntil = Long.MIN_VALUE; dark = false; responseMs.clear()
    }
}

/** 磁力计方向覆盖率：把单位方向分成 8（方位）× 4（仰角）= 32 格，统计覆盖了多少格。 */
class DirectionCoverage(private val azBins: Int = 8, private val elBins: Int = 4) {
    private val hit = BooleanArray(azBins * elBins)

    fun add(x: Double, y: Double, z: Double) {
        val n = sqrt(x * x + y * y + z * z)
        if (n < 1e-6) return
        val az = atan2(y, x) // -π..π
        val el = asin((z / n).coerceIn(-1.0, 1.0)) // -π/2..π/2
        val ai = (((az + Math.PI) / (2 * Math.PI)) * azBins).toInt().coerceIn(0, azBins - 1)
        val ei = (((el + Math.PI / 2) / Math.PI) * elBins).toInt().coerceIn(0, elBins - 1)
        hit[ei * azBins + ai] = true
    }

    fun coverage(): Double = hit.count { it }.toDouble() / hit.size

    fun reset() = hit.fill(false)
}

/** 六面法：每个轴正、负两面的读数 → 零偏和比例误差（只给数值，不判定）。 */
object SixFaceCalibration {
    data class Axis(val bias: Double, val scaleError: Double)

    /** faceMeans：每个面朝上时加速度三轴均值。缺面时对应轴返回 null。 */
    fun compute(faceMeans: Map<Face, DoubleArray>): List<Axis?> = (0..2).map { axis ->
        val pos = faceMeans.entries.firstOrNull { it.key.axis == axis && it.key.sign > 0 }?.value
        val neg = faceMeans.entries.firstOrNull { it.key.axis == axis && it.key.sign < 0 }?.value
        if (pos == null || neg == null) null
        else Axis(bias = (pos[axis] + neg[axis]) / 2, scaleError = (pos[axis] - neg[axis]) / (2 * STANDARD_GRAVITY) - 1)
    }
}

/**
 * 振动检测：加速度模长减去慢速均值（高通），超过阈值即判定振动出现。
 * 用于在振动指令发出后检测"出现没有、延迟多少、强度多大"。
 */
class VibrationDetector(private val threshold: Double = 0.25) {
    private var slow = Double.NaN
    var peak = 0.0
        private set
    var firstHitMs = -1L
        private set

    fun add(tMs: Long, x: Double, y: Double, z: Double) {
        val m = sqrt(x * x + y * y + z * z)
        slow = if (slow.isNaN()) m else slow * 0.9 + m * 0.1
        val hp = abs(m - slow)
        if (hp > peak) peak = hp
        if (hp > threshold && firstHitMs < 0) firstHitMs = tMs
    }

    fun resetPulse() {
        peak = 0.0; firstHitMs = -1
    }
}
