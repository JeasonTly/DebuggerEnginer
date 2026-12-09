package com.testengineer.agent.guide

import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.Json
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import org.json.JSONArray
import org.json.JSONObject

/** 一个引导步骤：时间参数 + 文字 + 示意图 + 检测和测量回调（回调都在 run.worker 线程上调用）。 */
class GuideStep(
    val spec: StepSpec,
    val titleRes: Int,
    val instrRes: Int,
    val illustration: Illustration,
    val param: String = "",
    /** 不可用（例如设备没有这个传感器）时自动跳过，note 写进步骤结果。 */
    val unavailableNote: String? = null,
    val satisfied: (Long) -> Boolean = { true },
    val disturbed: (Long) -> Boolean = { false },
    val status: (Long) -> String = { "" },
    val ok: (Long) -> Boolean? = { null },
    val progress: () -> Float = { 0f },
    val onStart: () -> Unit = {},
    val onMeasureStart: () -> Unit = {},
    val onEnd: (StepRecord) -> Unit = {},
)

/**
 * 把 StepMachine 接到手机界面、状态文件和 steps.json 上。
 * 每 100 毫秒驱动一次状态机；命令 next/skip/redo 来自电脑端广播或屏幕按钮。
 */
class GuideDriver(
    private val run: AgentRun,
    private val steps: List<GuideStep>,
    private val stepsFile: String = Protocol.STEPS_FILE,
    private val onDone: (List<StepRecord>) -> Unit,
) {
    private var host: GuideHost? = null
    private var running = false
    private val machine: StepMachine = StepMachine(steps.map { it.spec }, object : StepMachine.Listener {
        override fun onStepStart(index: Int, spec: StepSpec) {
            val step = steps[index]
            run.stepId = spec.id
            run.stepIndex = index
            run.stepTitle = run.str(step.titleRes)
            run.events.log("step_start", spec.id)
            if (step.unavailableNote != null) {
                // 在下一次 tick 跳过，避免在回调里重入状态机。
                run.worker.post { if (machine.spec?.id == spec.id) machine.skip(Clock.elapsed(), step.unavailableNote) }
                return
            }
            step.onStart()
            ui { h ->
                h.panel.setTitle(run.str(step.titleRes))
                h.panel.setInstruction(run.str(step.instrRes))
                h.panel.illustration.kind = step.illustration
                h.panel.illustration.param = step.param
                h.panel.showButtons(skip = true, redo = true, next = false)
                h.panel.cue(false)
                h.panel.speak(run.str(step.instrRes), run.lang)
            }
        }

        override fun onDetected(index: Int, spec: StepSpec) {
            run.events.log("step_detected", spec.id)
        }

        override fun onMeasureStart(index: Int, spec: StepSpec) {
            steps[index].onMeasureStart()
            ui { it.panel.setDetail(run.str(R.string.guide_keep_still)) }
        }

        override fun onMeasureRestart(index: Int, spec: StepSpec) {
            run.events.log("step_remeasure", spec.id)
            steps[index].onMeasureStart()
            ui { it.panel.setDetail(run.str(R.string.guide_touched_remeasure)) }
        }

        override fun onStepEnd(index: Int, spec: StepSpec, record: StepRecord) {
            try {
                steps[index].onEnd(record)
            } catch (e: Exception) {
                run.error("step ${spec.id}", e)
            }
            // 跳过或超时的步骤没有有效数据：测量值清空，报告里显示"无数据"，不参与观察提示。
            if (record.outcome != StepOutcome.COMPLETED) record.measurements.clear()
            run.events.log("step_end", "${spec.id} ${record.outcome.wire}${record.note?.let { " $it" } ?: ""}")
            run.count("steps_${record.outcome.wire}")
            write(machine.records + record)
            ui { h ->
                h.panel.setDetail("")
                h.panel.cue(true)
            }
        }

        override fun onAllDone(records: List<StepRecord>) {
            running = false
            run.stepId = null
            run.stepTitle = null
            run.stepStatus = null
            run.stepRemainingMs = -1
            write(records)
            onDone(records)
        }
    })

    private val ticker = object : Runnable {
        override fun run() {
            if (!running) return
            val now = Clock.elapsed()
            val idx = machine.index
            val step = steps.getOrNull(idx)
            if (step != null && step.unavailableNote == null) {
                val sat = try { step.satisfied(now) } catch (_: Exception) { false }
                val dist = machine.phase == StepMachine.Phase.MEASURE && try { step.disturbed(now) } catch (_: Exception) { false }
                machine.update(now, sat, dist)
            }
            publish(now)
            if (running) run.worker.postDelayed(this, 100)
        }
    }

    val isRunning: Boolean get() = running

    fun start() {
        run.status = RunStatus.GUIDING
        run.stepCount = steps.size
        running = true
        machine.start(Clock.elapsed())
        run.worker.post(ticker)
    }

    fun stop() {
        running = false
        run.worker.removeCallbacks(ticker)
    }

    fun command(cmd: String): Boolean {
        val now = Clock.elapsed()
        when (cmd) {
            "next" -> machine.next(now)
            "skip" -> machine.skip(now, "user")
            "redo" -> {
                val wasDone = !running
                machine.redo(now)
                if (wasDone && machine.phase != StepMachine.Phase.DONE) {
                    run.status = RunStatus.GUIDING
                    running = true
                    run.worker.post(ticker)
                }
            }
            else -> return false
        }
        return true
    }

    /** 采集阶段由模块自己决定何时结束（例如连拍完成）。 */
    fun completeMeasure() = machine.completeMeasure(Clock.elapsed())

    val phase: StepMachine.Phase get() = machine.phase

    fun attach(h: GuideHost, mode: GuidePanel.Mode = GuidePanel.Mode.FULL) {
        host = h
        h.panel.setMode(mode)
        h.panel.enableSpeech(run.plan.bool("tts", false))
        h.panel.onSkip = { run.worker.post { command("skip") } }
        h.panel.onRedo = { run.worker.post { command("redo") } }
        h.panel.onNext = { run.worker.post { command("next") } }
        val step = steps.getOrNull(machine.index)
        if (step != null) {
            h.panel.setTitle(run.str(step.titleRes))
            h.panel.setInstruction(run.str(step.instrRes))
            h.panel.illustration.kind = step.illustration
            h.panel.illustration.param = step.param
            h.panel.showButtons(skip = true, redo = true, next = false)
        }
    }

    fun detach() {
        host = null
    }

    fun records(): List<StepRecord> = machine.records.toList()

    private fun publish(now: Long) {
        val step = steps.getOrNull(machine.index) ?: return
        val status = try { step.status(now) } catch (_: Exception) { "" }
        val ok = try { step.ok(now) } catch (_: Exception) { null }
        val remaining = machine.remainingMs(now)
        run.stepStatus = status
        run.stepRemainingMs = remaining
        val frac = (machine.index + machine.holdFraction(now) * 0.5) / steps.size.coerceAtLeast(1)
        val prog = try { step.progress() } catch (_: Exception) { 0f }
        val phase = machine.phase
        ui { h ->
            h.panel.setStatus(status)
            h.panel.setStatusOk(ok)
            h.panel.setProgress(frac)
            h.panel.illustration.progress = prog
            val stepLabel = run.str(R.string.guide_step_of, machine.index + 1, steps.size)
            h.panel.setCountdown(
                when {
                    remaining < 0 -> stepLabel
                    phase == StepMachine.Phase.MEASURE -> stepLabel + " · " + run.str(R.string.guide_measuring_left, (remaining + 999) / 1000)
                    else -> stepLabel + " · " + run.str(R.string.guide_timeout_left, (remaining + 999) / 1000)
                },
            )
        }
    }

    private fun ui(block: (GuideHost) -> Unit) {
        val h = host ?: return
        run.main.post { if (host === h) block(h) }
    }

    private fun write(records: List<StepRecord>) {
        val arr = JSONArray()
        val byId = records.associateBy { it.id }
        for ((i, step) in steps.withIndex()) {
            val r = byId[step.spec.id] ?: continue
            arr.put(
                JSONObject()
                    .put("index", i)
                    .put("id", r.id)
                    .put("title", run.str(step.titleRes))
                    .put("outcome", r.outcome.wire)
                    .put("startedElapsedMs", r.startedMs)
                    .put("endedElapsedMs", r.endedMs)
                    .put("durationMs", r.durationMs)
                    .put("detectedElapsedMs", r.detectedMs)
                    .put("redoCount", r.redoCount)
                    .put("disturbCount", r.disturbCount)
                    .put("note", r.note ?: JSONObject.NULL)
                    .put("measurements", Json.wrap(r.measurements)),
            )
        }
        val o = JSONObject()
            .put("protocolVersion", Protocol.VERSION)
            .put("runId", run.runId)
            .put("module", run.moduleName)
            .put("stepCount", steps.size)
            .put("steps", arr)
        run.files.atomicWrite(stepsFile, o.toString(1))
    }
}
