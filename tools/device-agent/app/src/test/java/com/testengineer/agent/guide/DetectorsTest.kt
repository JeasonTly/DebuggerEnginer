package com.testengineer.agent.guide

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class DetectorsTest {
    private val g = STANDARD_GRAVITY

    @Test
    fun faceDetection() {
        assertEquals(Face.POS_Z, Face.of(0.1, -0.2, g))
        assertEquals(Face.NEG_X, Face.of(-g, 0.5, 0.3))
        assertEquals(Face.POS_Y, Face.of(0.0, 9.5, 1.0))
        assertNull(Face.of(5.0, 5.0, 5.0)) // 倾斜
        assertNull(Face.of(0.0, 0.0, 3.0)) // 自由落体或数据异常
    }

    @Test
    fun stillnessNeedsFullWindowBelowThreshold() {
        val d = StillnessDetector(windowMs = 1000, gyroThreshold = 0.05)
        for (t in 0..500 step 20) d.addGyro(t.toLong(), 0.01, 0.0, 0.0)
        assertFalse(d.isStill(500)) // 窗口不满
        for (t in 520..1100 step 20) d.addGyro(t.toLong(), 0.01, 0.0, 0.0)
        assertTrue(d.isStill(1100))
        d.addGyro(1120, 0.3, 0.0, 0.0)
        assertFalse(d.isStill(1120))
        assertTrue(d.disturbed())
    }

    @Test
    fun stillnessFallsBackToAccelerometer() {
        val d = StillnessDetector(windowMs = 1000)
        for (t in 0..1200 step 20) d.addAccel(t.toLong(), 0.0, 0.0, g + (if (t % 40 == 0) 0.01 else -0.01))
        assertTrue(d.isStill(1200))
    }

    @Test
    fun rotationIntegratesOneTurn() {
        val r = RotationIntegrator(2)
        val omega = Math.toRadians(90.0).toFloat() // 90°/s
        var t = 0L
        repeat(201) {
            r.add(t, floatArrayOf(0f, 0f, omega))
            t += 20_000_000 // 20 ms
        }
        assertTrue(abs(r.angleDeg - 360.0) < 1.0)
        assertTrue(r.reached())
        assertEquals(0, r.gapCount())
    }

    @Test
    fun rotationGapCounted() {
        val r = RotationIntegrator(0)
        var t = 0L
        repeat(50) { r.add(t, floatArrayOf(0.1f, 0f, 0f)); t += 10_000_000 }
        t += 200_000_000
        repeat(50) { r.add(t, floatArrayOf(0.1f, 0f, 0f)); t += 10_000_000 }
        assertEquals(1, r.gapCount())
        assertTrue(r.maxGapMs > 200)
    }

    @Test
    fun rotationVectorAccumulatesAngle() {
        val acc = RotationVectorAccumulator()
        for (deg in 0..180 step 10) {
            val half = Math.toRadians(deg / 2.0)
            acc.add(floatArrayOf(0f, 0f, kotlin.math.sin(half).toFloat(), kotlin.math.cos(half).toFloat()))
        }
        assertTrue(abs(acc.totalDeg - 180.0) < 0.5)
    }

    @Test
    fun proximityCyclesCountNearToFar() {
        val c = ToggleCounter(nearBelow = 2.5)
        var t = 0L
        repeat(3) {
            c.add(t, 5.0); t += 300
            c.add(t, 0.0); t += 300
            c.add(t, 5.0); t += 300
        }
        assertEquals(3, c.cycles)
        assertEquals(0.0, c.nearValue, 0.0)
        assertEquals(5.0, c.farValue, 0.0)
    }

    @Test
    fun lightCyclesUseReference() {
        val c = LightToggleCounter()
        var t = 0L
        repeat(21) { c.add(t, 300.0); t += 50 } // 前 1 秒取参照 300 lx
        repeat(3) {
            c.add(t, 20.0); t += 400
            c.add(t, 280.0); t += 400
        }
        assertEquals(3, c.cycles)
        assertEquals(20.0, c.minLux, 0.0)
        assertEquals(3, c.responseMs.size)
    }

    @Test
    fun coverageGrowsWithDirections() {
        val c = DirectionCoverage()
        c.add(30.0, 0.0, 0.0)
        assertEquals(1.0 / 32, c.coverage(), 1e-9)
        for (az in 0 until 360 step 15) for (el in listOf(-60, -20, 20, 60)) {
            val a = Math.toRadians(az.toDouble()); val e = Math.toRadians(el.toDouble())
            c.add(kotlin.math.cos(e) * kotlin.math.cos(a), kotlin.math.cos(e) * kotlin.math.sin(a), kotlin.math.sin(e))
        }
        assertEquals(1.0, c.coverage(), 1e-9)
    }

    @Test
    fun sixFaceBiasAndScale() {
        // x 轴零偏 +0.1，比例误差 +2%；y 轴理想；z 缺一面。
        val means = mapOf(
            Face.POS_X to doubleArrayOf(g * 1.02 + 0.1, 0.0, 0.0),
            Face.NEG_X to doubleArrayOf(-g * 1.02 + 0.1, 0.0, 0.0),
            Face.POS_Y to doubleArrayOf(0.0, g, 0.0),
            Face.NEG_Y to doubleArrayOf(0.0, -g, 0.0),
            Face.POS_Z to doubleArrayOf(0.0, 0.0, g),
        )
        val r = SixFaceCalibration.compute(means)
        assertEquals(0.1, r[0]!!.bias, 1e-9)
        assertEquals(0.02, r[0]!!.scaleError, 1e-9)
        assertEquals(0.0, r[1]!!.bias, 1e-9)
        assertNull(r[2])
    }

    @Test
    fun vibrationDetectedAfterOnset() {
        val v = VibrationDetector(threshold = 0.25)
        var t = 0L
        repeat(50) { v.add(t, 0.0, 0.0, g); t += 5 }
        assertEquals(-1L, v.firstHitMs)
        repeat(20) { i -> v.add(t, 0.0, 0.0, g + if (i % 2 == 0) 1.5 else -1.5); t += 5 }
        assertTrue(v.firstHitMs in 250L..270L)
        assertTrue(v.peak > 0.25)
    }
}
