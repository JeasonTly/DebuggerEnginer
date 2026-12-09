package com.testengineer.agent.modules.sensor

import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.os.Build
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.EndReason
import com.testengineer.agent.core.Json
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.RunningStats
import com.testengineer.agent.guide.DirectionCoverage
import com.testengineer.agent.guide.Face
import com.testengineer.agent.guide.GuideDriver
import com.testengineer.agent.guide.GuideStep
import com.testengineer.agent.guide.Illustration
import com.testengineer.agent.guide.LightToggleCounter
import com.testengineer.agent.guide.RotationIntegrator
import com.testengineer.agent.guide.RotationVectorAccumulator
import com.testengineer.agent.guide.STANDARD_GRAVITY
import com.testengineer.agent.guide.SixFaceCalibration
import com.testengineer.agent.guide.StepRecord
import com.testengineer.agent.guide.StepSpec
import com.testengineer.agent.guide.StillnessDetector
import com.testengineer.agent.guide.ToggleCounter
import com.testengineer.agent.guide.VibrationDetector
import com.testengineer.agent.modules.AgentModule
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.sqrt

/**
 * 传感器：先写清单，然后做引导式检查（mode=guided，需要人工）或长时采样（mode=long）。
 * guided 完成后如果 long_after=true，接着做长时采样直到截止时间。
 */
class SensorModule(run: AgentRun) : AgentModule(run), SensorEventListener {
    private val mode = run.plan.str("mode", "guided")
    override val needsUi: Boolean get() = mode == "guided"

    private val sm = run.context.getSystemService(SensorManager::class.java)
    private val accel = sm.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)
    private val gyro = sm.getDefaultSensor(Sensor.TYPE_GYROSCOPE)
    private val mag = sm.getDefaultSensor(Sensor.TYPE_MAGNETIC_FIELD)
    private val baro = sm.getDefaultSensor(Sensor.TYPE_PRESSURE)
    private val prox = sm.getDefaultSensor(Sensor.TYPE_PROXIMITY)
    private val light = sm.getDefaultSensor(Sensor.TYPE_LIGHT)
    private val rotVec = sm.getDefaultSensor(Sensor.TYPE_ROTATION_VECTOR) ?: sm.getDefaultSensor(Sensor.TYPE_GAME_ROTATION_VECTOR)
    private val vibrator: Vibrator? = if (Build.VERSION.SDK_INT >= 31) run.context.getSystemService(VibratorManager::class.java)?.defaultVibrator
    else @Suppress("DEPRECATION") run.context.getSystemService(Vibrator::class.java)

    private var driver: GuideDriver? = null
    private var long: LongSampler? = null
    private var host: GuideHost? = null

    // 最新读数
    private val a = DoubleArray(3)
    private var hasA = false
    private val still = StillnessDetector()
    private val strictStill = StillnessDetector(windowMs = 1000, gyroThreshold = 0.03, accelStdThreshold = 0.04)

    // 采集中的统计（MEASURE 阶段）
    private var measuring = false
    private val accStats = Array(3) { RunningStats() }
    private val accNorm = RunningStats()
    private val gyroStats = Array(3) { RunningStats() }
    private val magStats = Array(3) { RunningStats() }
    private val magNorm = RunningStats()
    private val baroStats = RunningStats()

    // 各步骤检测器
    private val rotation = Array(3) { RotationIntegrator(it) }
    private var rotAxis = -1
    private val rv = RotationVectorAccumulator()
    private val coverage = DirectionCoverage()
    private val magStepNorm = RunningStats()
    private val proxCounter = ToggleCounter(nearThreshold())
    private val lightCounter = LightToggleCounter()
    private val vib = VibrationDetector()
    private var vibMeasureActive = false
    private val vibResults = ArrayList<Map<String, Any?>>()
    private var vibPulseStart = 0L
    private val faceMeans = HashMap<Face, DoubleArray>()
    private var guidedRaw: com.testengineer.agent.core.CsvLog? = null
    private var currentStep = ""
    private var calibration: List<SixFaceCalibration.Axis?> = emptyList()

    override fun start() {
        run.files.atomicWrite("sensors/inventory.json", SensorInventory.json(sm).toString(1))
        run.events.log("sensor_inventory", sm.getSensorList(Sensor.TYPE_ALL).size.toString())
        if (mode == "long") {
            startLong()
            return
        }
        guidedRaw = com.testengineer.agent.core.CsvLog(run.files, "sensors/guided.csv", listOf("elapsed_ms", "step", "sensor", "x", "y", "z"))
        for (s in listOfNotNull(accel, gyro, mag, baro, prox, light, rotVec)) {
            sm.registerListener(this, s, SensorManager.SENSOR_DELAY_GAME, run.worker)
        }
        run.phase = "guided"
        driver = GuideDriver(run, buildSteps()) { records -> onGuideDone(records) }.also { it.start() }
    }

    private fun startLong() {
        run.phase = "long"
        run.status = RunStatus.RUNNING
        long = LongSampler(run, sm).also { it.start() }
    }

    private fun onGuideDone(records: List<StepRecord>) {
        sm.unregisterListener(this)
        guidedRaw?.flush()
        run.events.log("guide_done", records.joinToString(" ") { "${it.id}=${it.outcome.wire}" })
        val h = host
        if (h != null) run.main.post {
            h.panel.setTitle(run.str(R.string.guide_all_done))
            h.panel.setInstruction(if (run.plan.bool("long_after", false)) run.str(R.string.guide_can_unplug) else "")
            h.panel.setStatus("")
            h.panel.setCountdown("")
            h.panel.showButtons(skip = false, redo = true, next = false)
        }
        if (run.plan.bool("long_after", false)) startLong() else run.requestFinish(EndReason.DONE)
    }

    override fun tick(nowElapsed: Long) {
        long?.tick(nowElapsed)
        guidedRaw?.flush()
    }

    override fun stop() {
        driver?.stop()
        sm.unregisterListener(this)
        long?.stop()
    }

    override fun onCommand(cmd: String) {
        if (driver?.command(cmd) != true) super.onCommand(cmd)
    }

    override fun attachUi(host: GuideHost) {
        this.host = host
        driver?.attach(host)
    }

    override fun detachUi() {
        driver?.detach()
        host = null
    }

    override fun result(): JSONObject {
        val o = JSONObject().put("mode", mode)
        driver?.let { d -> o.put("steps", d.records().size) }
        if (calibration.isNotEmpty()) o.put("sixFace", Json.wrap(calibrationMap())) // 缺正面或反面的轴为 null
        long?.let { o.put("long", it.result()) }
        return o
    }

    // ---------------- 引导步骤 ----------------

    private fun buildSteps(): List<GuideStep> {
        val steps = ArrayList<GuideStep>()
        val noAccel = if (accel == null) "no_sensor" else null
        steps += GuideStep(
            StepSpec("sensor.flat", holdMs = 3000, timeoutMs = 120_000, measureMs = 10_000),
            R.string.sensor_flat_title, R.string.sensor_flat_instr, Illustration.PHONE_FLAT,
            unavailableNote = noAccel,
            satisfied = { now -> Face.of(a[0], a[1], a[2]) == Face.POS_Z && strictStill.isStill(now) },
            disturbed = { strictStill.disturbed() },
            status = { now -> faceStatus(Face.POS_Z) + if (strictStill.isStill(now)) "" else " · " + run.str(R.string.sensor_moving) },
            ok = { Face.of(a[0], a[1], a[2]) == Face.POS_Z },
            onMeasureStart = { resetMeasure(); measuring = true },
            onEnd = { rec ->
                measuring = false
                rec.measurements["accel"] = axesMap(accStats)
                rec.measurements["accel_norm_minus_g_mean"] = if (accNorm.n > 0) accNorm.mean - STANDARD_GRAVITY else null
                rec.measurements["accel_norm_std"] = if (accNorm.n > 1) accNorm.std else null
                if (gyro != null) rec.measurements["gyro_bias_noise"] = axesMap(gyroStats)
                if (mag != null) {
                    rec.measurements["mag"] = axesMap(magStats)
                    rec.measurements["mag_norm"] = magNorm.toMap()
                }
                if (baro != null) rec.measurements["pressure_hpa"] = baroStats.toMap()
            },
        )
        for (face in Face.guideOrder) {
            steps += GuideStep(
                StepSpec("sensor.face.${face.label}", holdMs = 2000, timeoutMs = 60_000, measureMs = 1000),
                faceTitle(face), R.string.sensor_face_instr, Illustration.FACE, face.label,
                unavailableNote = noAccel,
                satisfied = { now -> Face.of(a[0], a[1], a[2]) == face && still.isStill(now) },
                status = { faceStatus(face) },
                ok = { Face.of(a[0], a[1], a[2]) == face },
                onMeasureStart = { resetMeasure(); measuring = true },
                onEnd = { rec ->
                    measuring = false
                    if (rec.outcome == com.testengineer.agent.guide.StepOutcome.COMPLETED && accStats[0].n > 0) {
                        val m = doubleArrayOf(accStats[0].mean, accStats[1].mean, accStats[2].mean)
                        faceMeans[face] = m
                        rec.measurements["accel_mean"] = m.toList()
                    } else {
                        faceMeans.remove(face)
                    }
                    if (face == Face.guideOrder.last()) calibration = SixFaceCalibration.compute(faceMeans)
                },
            )
        }
        for ((axis, name) in listOf(0 to "X", 1 to "Y", 2 to "Z")) {
            steps += GuideStep(
                StepSpec("sensor.rotate.${name.lowercase()}", holdMs = 0, timeoutMs = 60_000, measureMs = 0),
                R.string.sensor_rotate_title, R.string.sensor_rotate_instr, Illustration.ROTATE, name,
                unavailableNote = if (gyro == null) "no_sensor" else null,
                satisfied = { rotation[axis].reached(360.0) },
                status = { run.str(R.string.sensor_rotate_status, name, abs(rotation[axis].angleDeg).toInt()) },
                ok = { rotation[axis].reached(360.0) },
                progress = { (abs(rotation[axis].angleDeg) / 360.0).toFloat() },
                onStart = { rotation[axis].reset(); rv.reset(); rotAxis = axis },
                onEnd = { rec ->
                    rotAxis = -1
                    rec.measurements["gyro_angle_deg"] = rotation[axis].angleDeg
                    rec.measurements["rotation_vector_deg"] = if (rotVec != null) rv.totalDeg else null
                    rec.measurements["diff_deg"] = if (rotVec != null) abs(rotation[axis].angleDeg) - rv.totalDeg else null
                    rec.measurements["gyro_gaps"] = rotation[axis].gapCount()
                    rec.measurements["gyro_max_gap_ms"] = rotation[axis].maxGapMs
                    rec.measurements["gyro_samples"] = rotation[axis].samples
                },
            )
        }
        steps += GuideStep(
            StepSpec("sensor.mag", holdMs = 0, timeoutMs = 90_000, measureMs = 0),
            R.string.sensor_mag_title, R.string.sensor_mag_instr, Illustration.FIGURE8,
            unavailableNote = if (mag == null) "no_sensor" else null,
            satisfied = { coverage.coverage() >= 0.6 },
            status = { run.str(R.string.sensor_mag_status, (coverage.coverage() * 100).toInt(), magStepNorm.meanOrNaN.takeIf { !it.isNaN() }?.toInt() ?: 0) },
            progress = { (coverage.coverage() / 0.6).toFloat() },
            onStart = { coverage.reset(); magStepNorm.reset() },
            onEnd = { rec ->
                rec.measurements["coverage"] = coverage.coverage()
                rec.measurements["field_ut"] = magStepNorm.toMap()
                rec.measurements["reference_range_ut"] = listOf(25, 65)
            },
        )
        steps += GuideStep(
            StepSpec("sensor.proximity", holdMs = 0, timeoutMs = 60_000, measureMs = 0),
            R.string.sensor_prox_title, R.string.sensor_prox_instr, Illustration.COVER_EARPIECE,
            unavailableNote = if (prox == null) "no_sensor" else null,
            satisfied = { proxCounter.cycles >= 3 },
            status = { run.str(R.string.sensor_toggle_status, proxCounter.cycles.coerceAtMost(3), run.str(if (proxCounter.isNear) R.string.sensor_near else R.string.sensor_far)) },
            progress = { proxCounter.cycles / 3f },
            onStart = { proxCounter.reset() },
            onEnd = { rec ->
                rec.measurements["cycles"] = proxCounter.cycles
                rec.measurements["near_value"] = proxCounter.nearValue
                rec.measurements["far_value"] = proxCounter.farValue
                rec.measurements["max_range"] = prox?.maximumRange?.toDouble()
                rec.measurements["switch_elapsed_ms"] = proxCounter.switchTimes.toList()
            },
        )
        steps += GuideStep(
            StepSpec("sensor.light", holdMs = 0, timeoutMs = 60_000, measureMs = 0),
            R.string.sensor_light_title, R.string.sensor_light_instr, Illustration.COVER_TOP,
            unavailableNote = if (light == null) "no_sensor" else null,
            satisfied = { lightCounter.cycles >= 3 },
            status = { run.str(R.string.sensor_toggle_status, lightCounter.cycles.coerceAtMost(3), run.str(if (lightCounter.isDark) R.string.sensor_dark else R.string.sensor_bright)) },
            progress = { lightCounter.cycles / 3f },
            onStart = { lightCounter.reset() },
            onEnd = { rec ->
                rec.measurements["cycles"] = lightCounter.cycles
                rec.measurements["min_lux"] = lightCounter.minLux
                rec.measurements["max_lux"] = lightCounter.maxLux
                rec.measurements["dark_to_bright_ms"] = lightCounter.responseMs.toList()
            },
        )
        steps += GuideStep(
            StepSpec("sensor.vibration", holdMs = 2000, timeoutMs = 60_000, measureMs = 4800),
            R.string.sensor_vib_title, R.string.sensor_vib_instr, Illustration.VIBRATE,
            unavailableNote = if (accel == null) "no_sensor" else if (vibrator?.hasVibrator() != true) "no_vibrator" else null,
            satisfied = { now -> Face.of(a[0], a[1], a[2]) == Face.POS_Z && still.isStill(now) },
            status = { run.str(R.string.sensor_vib_status, vibResults.size) },
            onMeasureStart = { startVibrationPulses() },
            onEnd = { rec ->
                vibMeasureActive = false
                rec.measurements["pulses"] = vibResults.toList()
                rec.measurements["detected"] = vibResults.count { it["detected"] == true }
            },
        )
        return steps
    }

    private fun startVibrationPulses() {
        vibResults.clear()
        vibMeasureActive = true
        for (i in 0 until 3) {
            run.worker.postDelayed({
                if (!vibMeasureActive) return@postDelayed
                vib.resetPulse()
                vibPulseStart = Clock.elapsed()
                vibrator?.vibrate(VibrationEffect.createOneShot(300, VibrationEffect.DEFAULT_AMPLITUDE))
                run.worker.postDelayed({
                    if (!vibMeasureActive) return@postDelayed
                    vibResults += linkedMapOf(
                        "index" to i,
                        "detected" to (vib.firstHitMs >= 0),
                        "delay_ms" to if (vib.firstHitMs >= 0) vib.firstHitMs - vibPulseStart else null,
                        "peak_ms2" to vib.peak,
                    )
                }, 1200)
            }, 300L + i * 1500L)
        }
    }

    private fun faceTitle(f: Face): Int = when (f) {
        Face.POS_Z -> R.string.sensor_face_screen
        Face.NEG_Z -> R.string.sensor_face_back
        Face.NEG_X -> R.string.sensor_face_left
        Face.POS_X -> R.string.sensor_face_right
        Face.POS_Y -> R.string.sensor_face_top
        Face.NEG_Y -> R.string.sensor_face_bottom
    }

    private fun faceStatus(target: Face): String {
        val f = if (hasA) Face.of(a[0], a[1], a[2]) else null
        return run.str(R.string.sensor_face_status, f?.label ?: "—", target.label) + if (f == target) " ✓" else ""
    }

    private fun resetMeasure() {
        (accStats + gyroStats + magStats).forEach { it.reset() }
        accNorm.reset(); magNorm.reset(); baroStats.reset()
    }

    private fun axesMap(s: Array<RunningStats>): Map<String, Any?> = linkedMapOf("x" to s[0].toMap(), "y" to s[1].toMap(), "z" to s[2].toMap())

    private fun calibrationMap(): Map<String, Any?> = linkedMapOf(
        *listOf("x", "y", "z").mapIndexed { i, n ->
            n to calibration.getOrNull(i)?.let { linkedMapOf("bias_ms2" to it.bias, "scale_error" to it.scaleError) }
        }.toTypedArray(),
    )

    private fun nearThreshold(): Double {
        val r = prox?.maximumRange?.toDouble() ?: 5.0
        return if (r <= 0) 1.0 else minOf(r * 0.5, 3.0)
    }

    // ---------------- 传感器回调（worker 线程） ----------------

    override fun onSensorChanged(e: SensorEvent) {
        val now = Clock.elapsed()
        val v = e.values
        val x = v[0].toDouble()
        val y = if (v.size > 1) v[1].toDouble() else 0.0
        val z = if (v.size > 2) v[2].toDouble() else 0.0
        when (e.sensor.type) {
            Sensor.TYPE_ACCELEROMETER -> {
                a[0] = x; a[1] = y; a[2] = z; hasA = true
                still.addAccel(now, x, y, z); strictStill.addAccel(now, x, y, z)
                if (measuring) {
                    accStats[0].add(x); accStats[1].add(y); accStats[2].add(z)
                    accNorm.add(sqrt(x * x + y * y + z * z))
                }
                if (vibMeasureActive) vib.add(now, x, y, z)
            }
            Sensor.TYPE_GYROSCOPE -> {
                still.addGyro(now, x, y, z); strictStill.addGyro(now, x, y, z)
                if (measuring) { gyroStats[0].add(x); gyroStats[1].add(y); gyroStats[2].add(z) }
                if (rotAxis >= 0) rotation[rotAxis].add(e.timestamp, v)
            }
            Sensor.TYPE_MAGNETIC_FIELD -> {
                if (measuring) {
                    magStats[0].add(x); magStats[1].add(y); magStats[2].add(z)
                    magNorm.add(sqrt(x * x + y * y + z * z))
                }
                coverage.add(x, y, z)
                magStepNorm.add(sqrt(x * x + y * y + z * z))
            }
            Sensor.TYPE_PRESSURE -> if (measuring) baroStats.add(x)
            Sensor.TYPE_PROXIMITY -> proxCounter.add(now, x)
            Sensor.TYPE_LIGHT -> lightCounter.add(now, x)
            Sensor.TYPE_ROTATION_VECTOR, Sensor.TYPE_GAME_ROTATION_VECTOR -> if (rotAxis >= 0) rv.add(v)
        }
        val step = run.stepId ?: return
        if (step != currentStep) currentStep = step
        guidedRaw?.row(listOf(now, step, e.sensor.type, x, y, z))
    }

    override fun onAccuracyChanged(sensor: Sensor, accuracy: Int) {}
}
