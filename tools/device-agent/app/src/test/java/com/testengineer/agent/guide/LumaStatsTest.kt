package com.testengineer.agent.guide

import com.testengineer.agent.modules.camera.LumaStats
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class LumaStatsTest {
    @Test
    fun flatImageHasZeroSharpness() {
        val w = 120; val h = 90
        val y = ByteArray(w * h) { 100 }
        val r = LumaStats.center(y, w, h, w)
        assertEquals(100.0, r.mean, 1e-9)
        assertEquals(0.0, r.sharpness, 1e-9)
    }

    @Test
    fun checkerIsSharperThanBlurred() {
        val w = 120; val h = 90
        val sharp = ByteArray(w * h) { i -> if (((i % w) / 2 + (i / w) / 2) % 2 == 0) 30 else 220.toByte() }
        val soft = ByteArray(w * h) { i -> (100 + ((i % w) % 8)).toByte() }
        assertTrue(LumaStats.center(sharp, w, h, w).sharpness > LumaStats.center(soft, w, h, w).sharpness * 10)
    }
}
