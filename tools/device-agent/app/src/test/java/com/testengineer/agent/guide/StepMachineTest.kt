package com.testengineer.agent.guide

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class StepMachineTest {
    private class Rec : StepMachine.Listener {
        val events = ArrayList<String>()
        var done: List<StepRecord>? = null
        override fun onStepStart(index: Int, spec: StepSpec) { events += "start:${spec.id}" }
        override fun onMeasureStart(index: Int, spec: StepSpec) { events += "measure:${spec.id}" }
        override fun onMeasureRestart(index: Int, spec: StepSpec) { events += "remeasure:${spec.id}" }
        override fun onStepEnd(index: Int, spec: StepSpec, record: StepRecord) { events += "end:${spec.id}:${record.outcome.wire}" }
        override fun onAllDone(records: List<StepRecord>) { done = records }
    }

    @Test
    fun holdThenMeasureThenComplete() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", holdMs = 1000, timeoutMs = 10_000, measureMs = 2000)), l)
        m.start(0)
        m.update(100, satisfied = true)
        m.update(600, satisfied = true)
        assertEquals(StepMachine.Phase.HOLD, m.phase)
        m.update(1100, satisfied = true)
        assertEquals(StepMachine.Phase.MEASURE, m.phase)
        m.update(3200, satisfied = false)
        assertEquals(StepMachine.Phase.DONE, m.phase)
        assertEquals(StepOutcome.COMPLETED, l.done!!.single().outcome)
        assertEquals(1100L, l.done!!.single().detectedMs)
    }

    @Test
    fun holdBrokenReturnsToDetect() {
        val m = StepMachine(listOf(StepSpec("a", holdMs = 1000, timeoutMs = 0, measureMs = 0)), Rec())
        m.start(0)
        m.update(100, true)
        m.update(500, false)
        assertEquals(StepMachine.Phase.DETECT, m.phase)
        m.update(600, true)
        m.update(1500, true)
        assertEquals(StepMachine.Phase.HOLD, m.phase)
        m.update(1600, true)
        assertEquals(StepMachine.Phase.DONE, m.phase)
    }

    @Test
    fun timeoutAdvancesToNextStep() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", 0, 5000, 0), StepSpec("b", 0, 5000, 0)), l)
        m.start(0)
        m.update(4999, false)
        assertEquals(0, m.index)
        m.update(5000, false)
        assertEquals(1, m.index)
        m.update(5100, true)
        assertEquals(listOf(StepOutcome.TIMEOUT, StepOutcome.COMPLETED), l.done!!.map { it.outcome })
    }

    @Test
    fun disturbanceRestartsMeasureUpToLimit() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", 0, 0, 1000, maxRemeasure = 2)), l)
        m.start(0)
        m.update(0, true)
        m.update(500, true, disturbed = true)
        m.update(1400, true)
        assertEquals(StepMachine.Phase.MEASURE, m.phase) // 重新计时，1500 才结束
        m.update(1600, true, disturbed = true)
        m.update(2000, true, disturbed = true) // 超过上限：不再重采，只计数
        m.update(2600, true)
        val r = l.done!!.single()
        assertEquals(3, r.disturbCount)
        assertEquals("disturbed", r.note)
        assertEquals(2, l.events.count { it.startsWith("remeasure") })
    }

    @Test
    fun skipAndRedo() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", 0, 0, 0), StepSpec("b", 0, 0, 0)), l)
        m.start(0)
        m.skip(10, "user")
        assertEquals(1, m.index)
        m.redo(20) // 重做当前步骤 b
        assertEquals(1, m.index)
        m.update(30, true)
        val recs = l.done!!
        assertEquals(StepOutcome.SKIPPED, recs[0].outcome)
        assertEquals("user", recs[0].note)
        assertEquals(1, recs[1].redoCount)
    }

    @Test
    fun redoAfterDoneRepeatsLastStep() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", 0, 0, 0)), l)
        m.start(0)
        m.update(1, true)
        assertEquals(StepMachine.Phase.DONE, m.phase)
        m.redo(10)
        assertEquals(StepMachine.Phase.DETECT, m.phase)
        m.update(20, true)
        assertEquals(1, l.done!!.single().redoCount)
    }

    @Test
    fun nextForcesDetectionAndCompleteMeasureEnds() {
        val l = Rec()
        val m = StepMachine(listOf(StepSpec("a", 3000, 0, 60_000)), l)
        m.start(0)
        m.next(100)
        assertEquals(StepMachine.Phase.MEASURE, m.phase)
        m.completeMeasure(200)
        assertEquals(StepMachine.Phase.DONE, m.phase)
        assertTrue(l.done!!.single().outcome == StepOutcome.COMPLETED)
    }
}
