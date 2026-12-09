package com.testengineer.agent.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class DspTest {
    private val rate = 48000

    @Test
    fun goertzelMeasuresToneAmplitude() {
        val x = Dsp.sine(rate, 1000.0, 0.5, 0.5)
        assertEquals(0.5, Dsp.goertzelAmplitude(x, rate, 1000.0), 0.01)
        assertTrue(Dsp.goertzelAmplitude(x, rate, 3000.0) < 0.01)
        assertEquals(20 * kotlin.math.log10(0.5), Dsp.toDb(0.5), 1e-9)
    }

    @Test
    fun xcorrFindsKnownDelay() {
        val ref = Dsp.sine(rate, 1000.0, 0.2, 0.5) + Dsp.logSweep(rate, 100.0, 12000.0, 0.5, 0.5)
        val delay = 1234
        val rec = DoubleArray(ref.size + rate / 2)
        val rnd = java.util.Random(1)
        for (i in rec.indices) rec[i] = rnd.nextGaussian() * 0.01
        for (i in ref.indices) rec[i + delay] += ref[i] * 0.3
        val (lag, corr) = Dsp.delayByXcorr(rec, ref, rate / 2)
        assertEquals(delay, lag)
        assertTrue(corr > 0.5)
    }

    @Test
    fun fftRoundTrip() {
        val re = DoubleArray(64) { kotlin.math.sin(it * 0.3) }
        val orig = re.copyOf()
        val im = DoubleArray(64)
        Dsp.fft(re, im, false)
        Dsp.fft(re, im, true)
        for (i in re.indices) assertEquals(orig[i], re[i], 1e-9)
    }

    @Test
    fun sweepTimeMatchesInstantFrequency() {
        val t = Dsp.sweepTimeOf(1000.0, 100.0, 10000.0, 2.0)
        assertEquals(1.0, t, 1e-9) // 100→10k 对数中点是 1 kHz
        val sweep = Dsp.logSweep(rate, 100.0, 10000.0, 2.0, 0.5)
        // 1 kHz 附近的窗口里 1 kHz 分量最强
        val from = ((t - 0.02) * rate).toInt(); val to = ((t + 0.02) * rate).toInt()
        val a1k = Dsp.goertzelAmplitude(sweep, rate, 1000.0, from, to)
        val a4k = Dsp.goertzelAmplitude(sweep, rate, 4000.0, from, to)
        assertTrue(a1k > a4k * 3)
    }

    @Test
    fun rmsOfSine() {
        val x = Dsp.sine(rate, 440.0, 1.0, 1.0)
        assertTrue(abs(Dsp.rms(x) - 1 / kotlin.math.sqrt(2.0)) < 1e-3)
    }
}
