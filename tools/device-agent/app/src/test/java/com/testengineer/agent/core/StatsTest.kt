package com.testengineer.agent.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class StatsTest {
    @Test
    fun percentileInterpolates() {
        val v = doubleArrayOf(1.0, 2.0, 3.0, 4.0, 5.0)
        assertEquals(3.0, Stats.percentile(v, 0.5), 1e-9)
        assertEquals(4.6, Stats.percentile(v, 0.9), 1e-9)
        assertTrue(Stats.percentile(DoubleArray(0), 0.5).isNaN())
    }

    @Test
    fun runningStatsMatchesDirect() {
        val s = RunningStats()
        listOf(2.0, 4.0, 4.0, 4.0, 5.0, 5.0, 7.0, 9.0).forEach { s.add(it) }
        assertEquals(5.0, s.mean, 1e-9)
        assertEquals(2.138, s.std, 1e-3)
        assertEquals(2.0, s.min, 0.0)
        assertEquals(9.0, s.max, 0.0)
    }

    @Test
    fun madAndCv() {
        assertEquals(1.0, Stats.mad(listOf(1.0, 2.0, 3.0, 4.0, 100.0)), 1e-9)
        assertEquals(0.0, Stats.cv(listOf(3.0, 3.0, 3.0)), 1e-9)
    }

    @Test
    fun timeWindowDropsOld() {
        val w = TimeWindow(1000)
        w.add(0, 1.0); w.add(500, 2.0); w.add(1600, 3.0)
        assertEquals(listOf(3.0), w.list())
    }

    @Test
    fun csvFormatting() {
        assertEquals("1.5", CsvLog.format(1.5))
        assertEquals("", CsvLog.format(Double.NaN))
        assertEquals("1", CsvLog.format(true))
        assertEquals("\"a,b\"", CsvLog.format("a,b"))
        assertEquals("0.333", Fmt.num(1.0 / 3))
    }

    @Test
    fun runIdSanitizing() {
        assertEquals("abc-1_2.x", Protocol.sanitizeRunId("abc-1_2.x"))
        assertEquals(null, Protocol.sanitizeRunId("../etc"))
        assertEquals(null, Protocol.sanitizeRunId("a/b"))
        assertEquals(null, Protocol.sanitizeRunId(""))
    }
}
