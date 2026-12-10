package com.testengineer.agent.modules.camera

import android.graphics.SurfaceTexture
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureResult
import android.view.Surface
import android.view.TextureView
import android.widget.FrameLayout
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.EndReason
import com.testengineer.agent.core.Json
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.core.TimeWindow
import com.testengineer.agent.guide.GuideDriver
import com.testengineer.agent.guide.GuidePanel
import com.testengineer.agent.guide.GuideStep
import com.testengineer.agent.guide.Illustration
import com.testengineer.agent.guide.StepRecord
import com.testengineer.agent.guide.StepSpec
import com.testengineer.agent.guide.StillnessDetector
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.sqrt

/**
 * 相机拍照比对。每个摄像头一个引导步骤：
 *  - DETECT/HOLD：摆位。预览叠加取景框和中心十字，实时显示中心清晰度和亮度；陀螺仪静止 3 秒且光线稳定判定摆好（或电脑端 next）。
 *  - MEASURE：自动连拍。每种模式（auto / locked）拍 shots 张，间隔 interval_ms；拍摄时有晃动则标记并补拍。
 * 之后可选相机压力（phases 含 stress）：按间隔拍照、切换摄像头、反复打开关闭，直到截止时间。
 * plan：cameras（id 列表，默认第一个后置），modes，shots（5），interval_ms（2000），max_mp（13），
 * phases（place,burst[,stress]），stress_interval_s（60），stress_switch，stress_reopen，stress_keep_all，place_note。
 */
class CameraModule(run: AgentRun) : AgentModule(run), SensorEventListener {
    private val cm = run.context.getSystemService(CameraManager::class.java)
    private val sm = run.context.getSystemService(SensorManager::class.java)
    private val phases = run.plan.strList("phases", listOf("place", "burst"))
    override val needsUi: Boolean get() = phases.contains("place")

    private val cameras = run.plan.strList("cameras").filter { it in cm.cameraIdList }.ifEmpty { listOfNotNull(CameraUtil.defaultId(cm)) }
    private val modes = run.plan.strList("modes", listOf("auto", "locked"))
    private val shots = run.plan.int("shots", 5).coerceIn(1, 50)
    private val intervalMs = run.plan.long("interval_ms", 2000).coerceAtLeast(300)
    private val maxMp = run.plan.double("max_mp", 13.0)

    private var rig: CameraRig? = null
    private var driver: GuideDriver? = null
    private var host: GuideHost? = null
    private var textureView: TextureView? = null
    @Volatile private var previewSurface: Surface? = null
    private lateinit var load: CsvLog
    private lateinit var stressCsv: CsvLog

    private val still = StillnessDetector(windowMs = 3000, gyroThreshold = 0.03)
    private val luxWindow = TimeWindow(3000)
    @Volatile private var lux = Double.NaN
    @Volatile private var gyroMax = 0.0
    private var seq = 0
    private var shotsTotal = 0
    private var retakes = 0
    private var failures = 0
    private var lightChanges = 0
    private val burstSummaries = ArrayList<JSONObject>()
    private var currentCamera = ""
    private var burstActive = false

    // 压力
    private var stressActive = false
    private var stressIndex = 0
    private val stressOpenMs = ArrayList<Double>()
    private val stressLatency = ArrayList<Double>()
    private var stressFails = 0
    private var stressErrors = 0
    private var lastKeptHour = -1L
    /** stress_keep_all=true 时压力拍照每张原图都保留，否则每小时只留第一张成功的。 */
    private val stressKeepAll = run.plan.bool("stress_keep_all", false)

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "phase", "camera", "lux", "center_sharpness", "center_mean", "still", "shots"))
        stressCsv = CsvLog(run.files, "camera-stress.csv", listOf("elapsed_ms", "camera", "open_ms", "latency_ms", "ok", "error", "kept", "file"))
        run.files.atomicWrite("cameras.json", CameraUtil.inventory(cm).toString(1))
        sm.getDefaultSensor(Sensor.TYPE_GYROSCOPE)?.let { sm.registerListener(this, it, SensorManager.SENSOR_DELAY_GAME, run.worker) }
        sm.getDefaultSensor(Sensor.TYPE_LIGHT)?.let { sm.registerListener(this, it, SensorManager.SENSOR_DELAY_NORMAL, run.worker) }
        if (cameras.isEmpty()) throw IllegalStateException("no camera")
        if (phases.contains("place") || phases.contains("burst")) startGuided() else startStress()
    }

    // ---------------- 摆位 + 连拍 ----------------

    private fun startGuided() {
        val place = phases.contains("place")
        val steps = cameras.map { id ->
            val front = CameraUtil.facingName(cm, id) == "front"
            GuideStep(
                StepSpec("camera.$id", holdMs = if (place) 3000 else 0, timeoutMs = if (place) run.plan.long("place_timeout_s", 900) * 1000 else 0, measureMs = 60 * 60_000L),
                if (front) R.string.camera_place_front_title else R.string.camera_place_title,
                if (front) R.string.camera_place_front_instr else R.string.camera_place_instr,
                Illustration.TRIPOD, id,
                satisfied = { now -> !place || (rig?.isOpen == true && still.isStill(now) && lightStable()) },
                status = { placeStatus() },
                ok = { still.isStill(Clock.elapsed()) && lightStable() },
                onStart = { openFor(id) },
                onMeasureStart = { startBurst(id) },
                onEnd = { rec -> endCameraStep(id, rec) },
            )
        }
        driver = GuideDriver(run, steps) { onGuidedDone() }.also { it.start() }
    }

    private fun lightStable(): Boolean {
        if (sm.getDefaultSensor(Sensor.TYPE_LIGHT) == null) return true
        if (luxWindow.spanMs() < 2000) return false
        val m = luxWindow.mean()
        return m <= 1.0 || luxWindow.std() / m < 0.05
    }

    private fun placeStatus(): String {
        val l = rig?.luma
        val st = run.str(if (still.isStill(Clock.elapsed())) R.string.camera_still else R.string.camera_moving)
        val lt = if (lux.isNaN()) "—" else lux.toInt().toString()
        return if (burstActive) run.str(R.string.camera_burst_status, currentCamera, shotsTotal)
        else run.str(R.string.camera_place_status, l?.sharpness?.toInt() ?: 0, l?.mean?.toInt() ?: 0, lt) + " · " + st
    }

    private fun openFor(id: String) {
        currentCamera = id
        run.phase = "place"
        rig?.close()
        val r = CameraRig(run, cm, id, maxMp)
        r.onError = { what ->
            failures++
            run.events.log("camera_$what", id)
        }
        rig = r
        r.open(previewSurface) { ms -> run.events.log(if (ms >= 0) "camera_opened" else "camera_open_failed", "$id ms=$ms jpeg=${r.jpegSize}") }
        ui { h -> h.panel.setMode(GuidePanel.Mode.PREVIEW) }
    }

    private inner class Burst(val id: String) {
        val photos = ArrayList<JSONObject>()
        var modeIdx = 0
        var shotIdx = 0
        var retakeLeft = 2
        var baseLux = Double.NaN
        var lightChanges = 0
        val lockInfo = JSONObject()
    }

    private var burst: Burst? = null

    private fun startBurst(id: String) {
        run.phase = "burst"
        burstActive = true
        burst = Burst(id)
        run.events.log("burst_start", id)
        ui { h -> h.panel.setDetail(run.str(R.string.camera_dont_touch)) }
        // 给自动对焦和曝光 1.5 秒收敛。
        run.worker.postDelayed({ nextShot() }, 1500)
    }

    private fun nextShot() {
        val b = burst ?: return
        val r = rig ?: return finishBurst()
        if (b.modeIdx >= modes.size) return finishBurst()
        val mode = modes[b.modeIdx]
        if (b.shotIdx == 0 && b.retakeLeft == 2) {
            if (mode == "locked") {
                val p = r.lock()
                b.lockInfo.put("manual", p.manual).put("exposureNs", p.exposureNs ?: JSONObject.NULL).put("iso", p.iso ?: JSONObject.NULL).put("postRawBoost", p.boost ?: JSONObject.NULL).put("focus", p.focus?.toDouble() ?: JSONObject.NULL)
                if (!p.manual) run.events.log("camera_lock_fallback", b.id)
                // 锁定后等 500 毫秒让设置生效。
                b.retakeLeft = 2
                run.worker.postDelayed({ shoot(b, mode) }, 500)
                return
            } else {
                r.unlock()
            }
        }
        shoot(b, mode)
    }

    private fun shoot(b: Burst, mode: String) {
        val r = rig ?: return finishBurst()
        gyroMax = 0.0
        val luxAt = lux
        val luma = r.luma
        r.capture { shot ->
            val shaken = gyroMax > run.plan.double("shake_rad_s", 0.08)
            seq++
            val meta = JSONObject()
                .put("seq", seq).put("camera", b.id).put("mode", mode).put("shot", b.shotIdx + 1)
                .put("elapsedMs", Clock.elapsed()).put("latencyMs", shot.latencyMs)
                .put("lux", if (luxAt.isNaN()) JSONObject.NULL else luxAt)
                .put("shaken", shaken).put("gyroMaxRadS", gyroMax)
                .put("previewCenterSharpness", luma?.sharpness ?: JSONObject.NULL)
                .put("previewCenterMean", luma?.mean ?: JSONObject.NULL)
                .put("error", shot.error ?: JSONObject.NULL)
            shot.result?.let { res -> putResult(meta, res, b.id) }
            if (shot.jpeg != null) {
                val name = "photos/%05d.jpg".format(seq)
                run.files.file(name).writeBytes(shot.jpeg)
                meta.put("file", name).put("bytes", shot.jpeg.size).put("width", r.jpegSize.width).put("height", r.jpegSize.height)
                shotsTotal++
            } else {
                failures++
                run.events.log("camera_capture_failed", "${b.id} ${shot.error}")
            }
            // 光线变化：和这组第一张相差超过 20%。
            if (!luxAt.isNaN()) {
                if (b.baseLux.isNaN()) b.baseLux = luxAt
                else if (b.baseLux > 1 && abs(luxAt - b.baseLux) / b.baseLux > run.plan.double("light_change_ratio", 0.2)) {
                    b.lightChanges++
                    lightChanges++
                    meta.put("lightChange", true)
                    run.events.log("light_change", "${b.id} lux=$luxAt base=${b.baseLux}")
                }
            }
            run.files.atomicWrite("photos/%05d.json".format(seq), meta.toString(1))
            b.photos += meta
            run.setCounter("photos", shotsTotal)
            if (shaken && b.retakeLeft > 0) {
                b.retakeLeft--
                retakes++
                run.events.log("camera_retake", "${b.id} seq=$seq")
            } else {
                b.shotIdx++
                b.retakeLeft = 2
                if (b.shotIdx >= shots) {
                    b.shotIdx = 0
                    b.modeIdx++
                }
            }
            run.worker.postDelayed({ nextShot() }, intervalMs)
        }
    }

    private fun putResult(meta: JSONObject, res: android.hardware.camera2.TotalCaptureResult, id: String) {
        meta.put("exposureNs", res.get(CaptureResult.SENSOR_EXPOSURE_TIME) ?: JSONObject.NULL)
        meta.put("iso", res.get(CaptureResult.SENSOR_SENSITIVITY) ?: JSONObject.NULL)
        meta.put("postRawBoost", res.get(CaptureResult.CONTROL_POST_RAW_SENSITIVITY_BOOST) ?: JSONObject.NULL)
        meta.put("focusDistance", res.get(CaptureResult.LENS_FOCUS_DISTANCE)?.toDouble() ?: JSONObject.NULL)
        meta.put("focalLength", res.get(CaptureResult.LENS_FOCAL_LENGTH)?.toDouble() ?: JSONObject.NULL)
        meta.put("aeState", res.get(CaptureResult.CONTROL_AE_STATE) ?: JSONObject.NULL)
        meta.put("afState", res.get(CaptureResult.CONTROL_AF_STATE) ?: JSONObject.NULL)
        meta.put("awbState", res.get(CaptureResult.CONTROL_AWB_STATE) ?: JSONObject.NULL)
        res.get(CaptureResult.COLOR_CORRECTION_GAINS)?.let { g -> meta.put("awbGains", JSONArray(listOf(g.red.toDouble(), g.greenEven.toDouble(), g.greenOdd.toDouble(), g.blue.toDouble()))) }
        meta.put("sensorTimestampNs", res.get(CaptureResult.SENSOR_TIMESTAMP) ?: JSONObject.NULL)
        meta.put("facing", CameraUtil.facingName(cm, id))
        meta.put("sensorOrientation", cm.getCameraCharacteristics(id).get(CameraCharacteristics.SENSOR_ORIENTATION) ?: JSONObject.NULL)
    }

    private fun finishBurst() {
        burstActive = false
        rig?.unlock()
        driver?.completeMeasure()
    }

    private fun endCameraStep(id: String, rec: StepRecord) {
        val b = burst
        burst = null
        burstActive = false
        val photos = b?.photos ?: emptyList()
        val summary = JSONObject()
            .put("camera", id)
            .put("facing", CameraUtil.facingName(cm, id))
            .put("photos", photos.count { it.has("file") })
            .put("shaken", photos.count { it.optBoolean("shaken") })
            .put("failed", photos.count { !it.has("file") })
            .put("lightChanges", b?.lightChanges ?: 0)
            .put("latencyMedianMs", Stats.median(photos.map { it.optDouble("latencyMs") }).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("lock", b?.lockInfo ?: JSONObject())
            .put("placeNote", run.plan.str("place_note", ""))
        burstSummaries += summary
        rec.measurements["burst"] = summary
        rec.measurements["first_seq"] = photos.firstOrNull()?.optInt("seq")
        rec.measurements["last_seq"] = photos.lastOrNull()?.optInt("seq")
        run.events.log("burst_end", summary.toString())
    }

    private fun onGuidedDone() {
        rig?.close()
        rig = null
        ui { h ->
            h.panel.setMode(GuidePanel.Mode.FULL)
            h.panel.setTitle(run.str(R.string.guide_all_done))
            h.panel.setInstruction(if (phases.contains("stress")) run.str(R.string.guide_can_unplug) else "")
            h.panel.setDetail("")
            h.panel.showButtons(skip = false, redo = true, next = false)
        }
        if (phases.contains("stress")) startStress() else run.requestFinish(EndReason.DONE)
    }

    // ---------------- 相机压力 ----------------

    private fun startStress() {
        run.status = RunStatus.RUNNING
        run.phase = "stress"
        stressActive = true
        scheduleStress(0)
    }

    private val stressStep = object : Runnable {
        override fun run() {
            if (!stressActive) return
            val switch = run.plan.bool("stress_switch", cameras.size > 1)
            val reopen = run.plan.bool("stress_reopen", true)
            val id = if (switch) cameras[stressIndex % cameras.size] else cameras[0]
            stressIndex++
            val needOpen = rig == null || rig?.id != id || reopen || rig?.isOpen != true
            val interval = run.plan.long("stress_interval_s", 60).coerceAtLeast(3) * 1000
            if (needOpen) {
                rig?.close()
                val r = CameraRig(run, cm, id, maxMp)
                r.onError = { what ->
                    stressErrors++
                    run.events.log("camera_$what", id)
                }
                rig = r
                r.open(null) { ms ->
                    if (!stressActive || rig !== r) return@open
                    if (ms < 0) {
                        stressFails++
                        val why = r.lastOpenError ?: "unknown"
                        stressCsv.row(listOf(Clock.elapsed(), id, null, null, false, "open_failed_$why", false, ""))
                        stressCsv.flush()
                        run.events.log("camera_open_failed", "$id $why")
                        r.close(); rig = null
                        scheduleStress(interval)
                    } else {
                        stressOpenMs += ms.toDouble()
                        // 下一步由 stressShot 调度；这里先取消可能残留的旧调度。
                        run.worker.removeCallbacks(this)
                        run.worker.postDelayed({ stressShot(id, ms, interval) }, 1000)
                    }
                }
            } else {
                stressShot(id, null, interval)
            }
        }
    }

    /** 压力循环只保留一个待执行的下一步，任何路径重复调度都会先取消旧的。 */
    private fun scheduleStress(delay: Long) {
        run.worker.removeCallbacks(stressStep)
        if (stressActive) run.worker.postDelayed(stressStep, delay)
    }

    private fun stressShot(id: String, openMs: Long?, interval: Long) {
        val r = rig ?: return scheduleStress(interval)
        r.capture { shot ->
            val ok = shot.jpeg != null
            if (ok) stressLatency += shot.latencyMs.toDouble() else stressFails++
            // 默认只保留每小时第一张成功的原图，其他的只保留指标；stress_keep_all 时全部保留。
            val hour = (Clock.elapsed() - run.startedElapsedMs) / 3_600_000
            var kept = false
            var file = ""
            seq++
            if (ok && (stressKeepAll || hour != lastKeptHour)) {
                lastKeptHour = hour
                kept = true
                file = "photos/stress-%05d.jpg".format(seq)
                run.files.file(file).writeBytes(shot.jpeg!!)
            }
            stressCsv.row(listOf(Clock.elapsed(), id, openMs, shot.latencyMs, ok, shot.error ?: "", kept, file))
            stressCsv.flush()
            run.setCounter("stress_shots", stressLatency.size)
            run.setCounter("stress_fails", stressFails)
            if (run.plan.bool("stress_reopen", true)) { rig?.close(); rig = null }
            scheduleStress(interval)
        }
    }

    // ---------------- 通用 ----------------

    override fun tick(nowElapsed: Long) {
        val l = rig?.luma
        load.row(listOf(nowElapsed, run.phase ?: "", rig?.id ?: "", if (lux.isNaN()) null else lux, l?.sharpness, l?.mean, still.isStill(nowElapsed), shotsTotal))
        load.flush()
    }

    override fun onSensorChanged(e: SensorEvent) {
        val now = Clock.elapsed()
        when (e.sensor.type) {
            Sensor.TYPE_GYROSCOPE -> {
                val x = e.values[0].toDouble(); val y = e.values[1].toDouble(); val z = e.values[2].toDouble()
                still.addGyro(now, x, y, z)
                val m = sqrt(x * x + y * y + z * z)
                if (m > gyroMax) gyroMax = m
            }
            Sensor.TYPE_LIGHT -> {
                lux = e.values[0].toDouble()
                luxWindow.add(now, lux)
            }
        }
    }

    override fun onAccuracyChanged(sensor: Sensor, accuracy: Int) {}

    override fun onCommand(cmd: String) {
        if (driver?.command(cmd) != true) super.onCommand(cmd)
    }

    override fun attachUi(host: GuideHost) {
        this.host = host
        driver?.attach(host, GuidePanel.Mode.PREVIEW)
        val tv = TextureView(host.activity)
        tv.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(st: SurfaceTexture, width: Int, height: Int) {
                val size = rig?.jpegSize
                // 预览用和 JPEG 同比例的较小尺寸。
                if (size != null) st.setDefaultBufferSize(1280, (1280L * size.height / size.width).toInt()) else st.setDefaultBufferSize(1280, 960)
                val s = Surface(st)
                previewSurface = s
                run.worker.post { if (!burstActive) rig?.setPreview(s) }
            }

            override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, width: Int, height: Int) {}

            override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                val s = previewSurface
                previewSurface = null
                run.worker.post { if (rig?.preview === s) rig?.setPreview(null) }
                return true
            }

            override fun onSurfaceTextureUpdated(st: SurfaceTexture) {}
        }
        host.content.addView(tv, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        host.content.addView(FramingOverlay(host.activity), FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        textureView = tv
    }

    override fun detachUi() {
        driver?.detach()
        textureView = null
        host = null
    }

    private fun ui(block: (GuideHost) -> Unit) {
        val h = host ?: return
        run.main.post { if (host === h) block(h) }
    }

    override fun stop() {
        stressActive = false
        run.worker.removeCallbacks(stressStep)
        driver?.stop()
        sm.unregisterListener(this)
        rig?.close()
        rig = null
    }

    override fun result(): JSONObject = JSONObject()
        .put("cameras", JSONArray(cameras))
        .put("modes", JSONArray(modes))
        .put("shotsPerMode", shots)
        .put("photos", shotsTotal)
        .put("retakes", retakes)
        .put("failures", failures)
        .put("lightChanges", lightChanges)
        .put("bursts", JSONArray(burstSummaries))
        .put("photoDir", run.files.file("photos").absolutePath)
        .put("stress", JSONObject()
            .put("shots", stressLatency.size)
            .put("fails", stressFails)
            .put("keepAll", stressKeepAll)
            .put("errors", stressErrors)
            .put("openMedianMs", Stats.median(stressOpenMs).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("latencyMedianMs", Stats.median(stressLatency).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("latencyP95Ms", Stats.percentile(stressLatency, 0.95).let { if (it.isNaN()) JSONObject.NULL else it }))
        .put("summary", Json.wrap(mapOf("lightChanges" to lightChanges)))
}
