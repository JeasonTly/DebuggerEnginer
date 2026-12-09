package com.testengineer.agent.guide

/** 一步的结果。 */
enum class StepOutcome(val wire: String) { COMPLETED("completed"), SKIPPED("skipped"), TIMEOUT("timeout") }

/** 步骤的时间参数（与界面无关，便于单测）。 */
data class StepSpec(
    val id: String,
    /** 满足条件后要保持多久才算完成，防止误判。 */
    val holdMs: Long,
    /** 从开始检测到完成的最长时间，超时记为 TIMEOUT 并进入下一步。≤0 表示不超时。 */
    val timeoutMs: Long,
    /** 完成后再采集多久的数据。 */
    val measureMs: Long,
    /** 采集期间被碰到时最多自动重采几次，超过后照常结束并标记。 */
    val maxRemeasure: Int = 3,
)

class StepRecord(
    val id: String,
    val startedMs: Long,
) {
    var outcome: StepOutcome = StepOutcome.SKIPPED
    var endedMs: Long = startedMs
    var detectedMs: Long = -1
    var redoCount: Int = 0
    var disturbCount: Int = 0
    var note: String? = null
    val measurements = LinkedHashMap<String, Any?>()
    val durationMs: Long get() = endedMs - startedMs
}

/**
 * 引导步骤的状态机：DETECT（等条件满足）→ HOLD（保持 holdMs）→ MEASURE（采 measureMs）→ 下一步。
 * - 条件在 HOLD 期间不再满足，回到 DETECT。
 * - DETECT + HOLD 总时长超过 timeoutMs，记 TIMEOUT 进入下一步（不卡住整个测试）。
 * - MEASURE 期间被碰到（disturbed），重新开始采集并计数。
 * 由调用方用同一个单调时钟驱动 [update]；所有回调同步发生在调用线程上。
 */
class StepMachine(
    private val specs: List<StepSpec>,
    private val listener: Listener,
) {
    enum class Phase { IDLE, DETECT, HOLD, MEASURE, DONE }

    interface Listener {
        fun onStepStart(index: Int, spec: StepSpec) {}
        fun onDetected(index: Int, spec: StepSpec) {}
        fun onMeasureStart(index: Int, spec: StepSpec) {}
        fun onMeasureRestart(index: Int, spec: StepSpec) {}
        /** 结束前调用，调用方往 record.measurements 里填测量值。 */
        fun onStepEnd(index: Int, spec: StepSpec, record: StepRecord) {}
        fun onAllDone(records: List<StepRecord>) {}
    }

    var phase: Phase = Phase.IDLE
        private set
    var index: Int = -1
        private set
    val records = ArrayList<StepRecord>()

    private var stepStart = 0L
    private var holdStart = 0L
    private var measureStart = 0L
    private var current: StepRecord? = null
    private var pendingRedo = 0

    val spec: StepSpec? get() = specs.getOrNull(index)
    val count: Int get() = specs.size

    fun start(now: Long) {
        records.clear()
        begin(0, now)
    }

    /** 每次有新数据或定时调用。satisfied：检测条件是否满足；disturbed：采集期间是否被碰到。 */
    fun update(now: Long, satisfied: Boolean, disturbed: Boolean = false) {
        val s = spec ?: return
        when (phase) {
            Phase.DETECT -> {
                if (timedOut(s, now)) return finish(now, StepOutcome.TIMEOUT)
                if (satisfied) {
                    holdStart = now
                    phase = Phase.HOLD
                    if (s.holdMs <= 0) detected(now)
                }
            }
            Phase.HOLD -> {
                if (!satisfied) {
                    phase = Phase.DETECT
                    if (timedOut(s, now)) finish(now, StepOutcome.TIMEOUT)
                    return
                }
                if (now - holdStart >= s.holdMs) detected(now) else if (timedOut(s, now)) finish(now, StepOutcome.TIMEOUT)
            }
            Phase.MEASURE -> {
                val rec = current ?: return
                if (disturbed && rec.disturbCount < s.maxRemeasure) {
                    rec.disturbCount++
                    measureStart = now
                    listener.onMeasureRestart(index, s)
                    return
                }
                if (disturbed) {
                    rec.disturbCount++
                    rec.note = "disturbed"
                }
                if (now - measureStart >= s.measureMs) finish(now, StepOutcome.COMPLETED)
            }
            else -> Unit
        }
    }

    /** 外部判定"已完成"（例如电脑端点了"已摆好"）：直接进入采集。 */
    fun next(now: Long) {
        if (phase == Phase.DETECT || phase == Phase.HOLD) detected(now)
    }

    /** 采集提前完成（例如连拍结束）：MEASURE 阶段直接记为完成。 */
    fun completeMeasure(now: Long) {
        if (phase == Phase.MEASURE) finish(now, StepOutcome.COMPLETED)
    }

    fun skip(now: Long, note: String? = null) {
        if (phase == Phase.IDLE || phase == Phase.DONE) return
        current?.note = note ?: current?.note
        finish(now, StepOutcome.SKIPPED)
    }

    /** 重做当前步骤；全部完成后调用则重做最后一步。 */
    fun redo(now: Long) {
        if (phase == Phase.IDLE || specs.isEmpty()) return
        val target = if (phase == Phase.DONE) specs.size - 1 else index
        val id = specs[target].id
        val prev = current?.takeIf { it.id == id }?.redoCount ?: records.lastOrNull { it.id == id }?.redoCount ?: 0
        records.removeAll { r -> specs.indexOfFirst { it.id == r.id } >= target }
        pendingRedo = prev + 1
        begin(target, now)
    }

    /** 剩余时间：DETECT/HOLD 阶段是离超时还剩多久，MEASURE 阶段是采集还剩多久；没有时返回 -1。 */
    fun remainingMs(now: Long): Long {
        val s = spec ?: return -1
        return when (phase) {
            Phase.DETECT, Phase.HOLD -> if (s.timeoutMs > 0) (s.timeoutMs - (now - stepStart)).coerceAtLeast(0) else -1
            Phase.MEASURE -> (s.measureMs - (now - measureStart)).coerceAtLeast(0)
            else -> -1
        }
    }

    /** HOLD 阶段已保持的比例 0..1。 */
    fun holdFraction(now: Long): Double {
        val s = spec ?: return 0.0
        return if (phase == Phase.HOLD && s.holdMs > 0) ((now - holdStart).toDouble() / s.holdMs).coerceIn(0.0, 1.0) else if (phase == Phase.MEASURE) 1.0 else 0.0
    }

    private fun timedOut(s: StepSpec, now: Long) = s.timeoutMs > 0 && now - stepStart >= s.timeoutMs

    private fun begin(i: Int, now: Long) {
        if (i >= specs.size) {
            phase = Phase.DONE
            index = specs.size
            current = null
            listener.onAllDone(records.toList())
            return
        }
        index = i
        stepStart = now
        phase = Phase.DETECT
        current = StepRecord(specs[i].id, now).also { it.redoCount = pendingRedo }
        pendingRedo = 0
        listener.onStepStart(i, specs[i])
    }

    private fun detected(now: Long) {
        val s = spec ?: return
        current?.detectedMs = now
        listener.onDetected(index, s)
        if (s.measureMs <= 0) {
            finish(now, StepOutcome.COMPLETED)
        } else {
            measureStart = now
            phase = Phase.MEASURE
            listener.onMeasureStart(index, s)
        }
    }

    private fun finish(now: Long, outcome: StepOutcome) {
        val s = spec ?: return
        val rec = current ?: return
        rec.outcome = outcome
        rec.endedMs = now
        listener.onStepEnd(index, s, rec)
        records.add(rec)
        current = null
        begin(index + 1, now)
    }
}
