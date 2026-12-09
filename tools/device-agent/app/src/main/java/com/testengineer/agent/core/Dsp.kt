package com.testengineer.agent.core

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.ln
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.sin
import kotlin.math.sqrt

/** 回环和录音分析用的信号处理，纯 Kotlin，样本取值范围 -1..1。 */
object Dsp {
    const val FLOOR_DB = -120.0

    fun toDb(linear: Double): Double = if (linear <= 1e-6) FLOOR_DB else 20 * log10(linear)

    fun rms(x: DoubleArray, from: Int = 0, to: Int = x.size): Double {
        val a = from.coerceIn(0, x.size)
        val b = to.coerceIn(a, x.size)
        if (b <= a) return 0.0
        var s = 0.0
        for (i in a until b) s += x[i] * x[i]
        return sqrt(s / (b - a))
    }

    fun shortsToDoubles(s: ShortArray, n: Int = s.size): DoubleArray = DoubleArray(n) { s[it] / 32768.0 }

    /** Goertzel：单一频率的幅度（正弦峰值，满幅正弦约为 1.0）。 */
    fun goertzelAmplitude(x: DoubleArray, rate: Int, freq: Double, from: Int = 0, to: Int = x.size): Double {
        val a = from.coerceIn(0, x.size)
        val b = to.coerceIn(a, x.size)
        val n = b - a
        if (n <= 0) return 0.0
        val w = 2 * PI * freq / rate
        val coeff = 2 * cos(w)
        var s1 = 0.0
        var s2 = 0.0
        for (i in a until b) {
            val s0 = x[i] + coeff * s1 - s2
            s2 = s1
            s1 = s0
        }
        val power = s1 * s1 + s2 * s2 - coeff * s1 * s2
        return 2 * sqrt(max(power, 0.0)) / n
    }

    fun sine(rate: Int, freq: Double, seconds: Double, amp: Double): DoubleArray {
        val n = (rate * seconds).toInt()
        return DoubleArray(n) { amp * sin(2 * PI * freq * it / rate) }
    }

    /** 对数扫频 f0 → f1。t 时刻的瞬时频率 f0·(f1/f0)^(t/T)。 */
    fun logSweep(rate: Int, f0: Double, f1: Double, seconds: Double, amp: Double): DoubleArray {
        val n = (rate * seconds).toInt()
        val k = ln(f1 / f0)
        return DoubleArray(n) { i ->
            val t = i.toDouble() / rate
            amp * sin(2 * PI * f0 * seconds / k * (exp(t / seconds * k) - 1))
        }
    }

    /** 对数扫频中频率 f 出现的时刻（秒）。 */
    fun sweepTimeOf(f: Double, f0: Double, f1: Double, seconds: Double): Double = seconds * ln(f / f0) / ln(f1 / f0)

    /**
     * 互相关求延迟：返回使 rec[i + lag] 与 ref[i] 最相关的 lag（0..maxLag 个样本），以及归一化峰值（0..1）。
     * 用 FFT 计算，长度取 2 的幂。
     */
    fun delayByXcorr(rec: DoubleArray, ref: DoubleArray, maxLag: Int): Pair<Int, Double> {
        val need = rec.size + ref.size
        var n = 1
        while (n < need) n = n shl 1
        val ar = DoubleArray(n); val ai = DoubleArray(n)
        val br = DoubleArray(n); val bi = DoubleArray(n)
        System.arraycopy(rec, 0, ar, 0, rec.size)
        System.arraycopy(ref, 0, br, 0, ref.size)
        fft(ar, ai, false)
        fft(br, bi, false)
        // rec ⋆ ref = IFFT(A · conj(B))
        for (i in 0 until n) {
            val r = ar[i] * br[i] + ai[i] * bi[i]
            val im = ai[i] * br[i] - ar[i] * bi[i]
            ar[i] = r; ai[i] = im
        }
        fft(ar, ai, true)
        var best = 0
        var bestV = Double.NEGATIVE_INFINITY
        val limit = minOf(maxLag, rec.size - 1)
        for (lag in 0..limit) {
            val v = ar[lag]
            if (v > bestV) { bestV = v; best = lag }
        }
        val eRef = ref.sumOf { it * it }
        val eRec = rec.sumOf { it * it }.coerceAtLeast(1e-12)
        val norm = if (eRef > 0) abs(bestV) / sqrt(eRef * eRec) else 0.0
        return best to norm.coerceIn(0.0, 1.0)
    }

    /** 原地迭代基 2 FFT。inverse=true 时结果已除以 n。 */
    fun fft(re: DoubleArray, im: DoubleArray, inverse: Boolean) {
        val n = re.size
        require(n == im.size && n and (n - 1) == 0) { "FFT length must be a power of 2" }
        var j = 0
        for (i in 1 until n) {
            var bit = n shr 1
            while (j and bit != 0) { j = j xor bit; bit = bit shr 1 }
            j = j xor bit
            if (i < j) {
                var t = re[i]; re[i] = re[j]; re[j] = t
                t = im[i]; im[i] = im[j]; im[j] = t
            }
        }
        var len = 2
        while (len <= n) {
            val ang = 2 * PI / len * (if (inverse) 1 else -1)
            val wr = cos(ang); val wi = sin(ang)
            var i = 0
            while (i < n) {
                var cr = 1.0; var ci = 0.0
                for (k in 0 until len / 2) {
                    val ur = re[i + k]; val ui = im[i + k]
                    val vr = re[i + k + len / 2] * cr - im[i + k + len / 2] * ci
                    val vi = re[i + k + len / 2] * ci + im[i + k + len / 2] * cr
                    re[i + k] = ur + vr; im[i + k] = ui + vi
                    re[i + k + len / 2] = ur - vr; im[i + k + len / 2] = ui - vi
                    val nr = cr * wr - ci * wi
                    ci = cr * wi + ci * wr
                    cr = nr
                }
                i += len
            }
            len = len shl 1
        }
        if (inverse) for (i in 0 until n) { re[i] /= n; im[i] /= n }
    }
}

/** 16 位 PCM WAV 写入：先写占位头，关闭时回填长度。 */
class WavWriter(file: java.io.File, private val rate: Int, private val channels: Int) {
    private val raf = java.io.RandomAccessFile(file, "rw")
    private var dataBytes = 0L

    init {
        raf.setLength(0)
        raf.write(ByteArray(44))
    }

    fun write(samples: ShortArray, count: Int) {
        val buf = java.nio.ByteBuffer.allocate(count * 2).order(java.nio.ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until count) buf.putShort(samples[i])
        raf.write(buf.array())
        dataBytes += count * 2
    }

    fun close() {
        val h = java.nio.ByteBuffer.allocate(44).order(java.nio.ByteOrder.LITTLE_ENDIAN)
        h.put("RIFF".toByteArray()).putInt((36 + dataBytes).toInt()).put("WAVE".toByteArray())
        h.put("fmt ".toByteArray()).putInt(16).putShort(1).putShort(channels.toShort()).putInt(rate)
            .putInt(rate * channels * 2).putShort((channels * 2).toShort()).putShort(16)
        h.put("data".toByteArray()).putInt(dataBytes.toInt())
        raf.seek(0)
        raf.write(h.array())
        raf.close()
    }
}
