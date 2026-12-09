package com.testengineer.agent.modules.gnss

import android.annotation.SuppressLint
import android.location.GnssMeasurementsEvent
import android.location.GnssStatus
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.location.OnNmeaMessageListener
import android.os.Bundle
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.EndReason
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.guide.GuideDriver
import com.testengineer.agent.guide.GuideStep
import com.testengineer.agent.guide.Illustration
import com.testengineer.agent.guide.StepOutcome
import com.testengineer.agent.guide.StepSpec
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

/**
 * GPS / GNSS（只用 LocationManager 的 GPS_PROVIDER，不依赖 Google Play 服务）。
 * phases：prepare（引导摆位，等首次定位）→ ttff（冷/温/热启动轮次）→ static（静态长时，直到截止时间）。
 * 全程写 gnss.nmea（NMEA 原文）和 gnss-status.csv（每秒一行）。
 */
@SuppressLint("MissingPermission")
class GnssModule(run: AgentRun) : AgentModule(run) {
    private val phases = run.plan.strList("phases", listOf("prepare", "ttff", "static"))
    override val needsUi: Boolean get() = phases.contains("prepare")

    private val lm = run.context.getSystemService(LocationManager::class.java)
    private lateinit var load: CsvLog
    private lateinit var statusCsv: CsvLog
    private lateinit var ttffCsv: CsvLog
    private val nmea by lazy { run.files.appender("gnss.nmea") }
    private var host: GuideHost? = null
    private var driver: GuideDriver? = null

    // 最新卫星状态
    @Volatile private var status: GnssStatus? = null
    @Volatile private var lastFix: Location? = null
    @Volatile private var lastFixElapsed = 0L
    private var fixSeconds = 0L
    private var statusSeconds = 0L
    private var fixLosses = 0
    private var hadFix = false
    private var lossStart = 0L
    private val lossDurations = ArrayList<Long>()
    private val staticPoints = ArrayList<DoubleArray>()
    private val top4History = ArrayList<Double>()
    private var measurementsSupported: Boolean? = null
    private var measurementEvents = 0L

    // TTFF
    private val ttffRounds = ArrayList<JSONObject>()
    private var roundKind = ""
    private var roundIndex = 0
    private var roundStart = 0L
    private var roundActive = false
    private var roundSystemTtff = -1
    private var roundQueue = ArrayList<String>()
    private var deleteOk: Boolean? = null

    private var phase = ""
    private var listening = false

    private val locListener = object : LocationListener {
        override fun onLocationChanged(location: Location) = onFix(location)
        override fun onProviderEnabled(provider: String) { run.events.log("gnss_provider_enabled", provider) }
        override fun onProviderDisabled(provider: String) { run.events.log("gnss_provider_disabled", provider) }
        @Deprecated("Deprecated in Java")
        override fun onStatusChanged(provider: String?, status: Int, extras: Bundle?) {}
    }

    private val statusCallback = object : GnssStatus.Callback() {
        override fun onSatelliteStatusChanged(s: GnssStatus) { status = s }
        override fun onFirstFix(ttffMillis: Int) {
            run.events.log("gnss_first_fix_system", ttffMillis.toString())
            if (roundActive) roundSystemTtff = ttffMillis
        }
        override fun onStarted() { run.events.log("gnss_started") }
        override fun onStopped() { run.events.log("gnss_stopped") }
    }

    private val nmeaListener = OnNmeaMessageListener { message, _ ->
        nmea.line(message.trimEnd())
    }

    private val measListener = object : GnssMeasurementsEvent.Callback() {
        override fun onGnssMeasurementsReceived(eventArgs: GnssMeasurementsEvent) {
            measurementEvents++
            measurementsSupported = true
        }
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "phase", "has_fix", "sats_visible", "sats_used", "top4_cn0"))
        statusCsv = CsvLog(
            run.files, "gnss-status.csv",
            listOf("elapsed_ms", "phase", "has_fix", "lat", "lon", "alt_m", "acc_m", "speed_mps", "sats_visible", "sats_used", "used_gps", "used_glonass", "used_beidou", "used_galileo", "used_qzss", "used_other", "top4_cn0", "max_cn0", "dual_freq"),
        )
        ttffCsv = CsvLog(run.files, "gnss-ttff.csv", listOf("round", "kind", "ok", "ttff_ms", "ttff_system_ms", "sats_used", "acc_m", "delete_aiding_ok", "start_elapsed_ms"))
        if (!lm.isProviderEnabled(LocationManager.GPS_PROVIDER)) {
            run.events.log("gnss_location_disabled", "")
            run.lastError = "location disabled"
        }
        lm.registerGnssStatusCallback(statusCallback, run.worker)
        lm.addNmeaListener(nmeaListener, run.worker)
        if (android.os.Build.VERSION.SDK_INT >= 31) {
            measurementsSupported = lm.gnssCapabilities.hasMeasurements()
            run.events.log("gnss_capabilities", "measurements=$measurementsSupported")
        }
        if (run.plan.bool("raw_measurements", true)) {
            try {
                lm.registerGnssMeasurementsCallback(measListener, run.worker)
            } catch (e: Exception) {
                run.events.log("gnss_measurements_unavailable", e.message ?: "")
            }
        }
        nextPhase()
    }

    private fun nextPhase() {
        val idx = if (phase.isEmpty()) 0 else phases.indexOf(phase) + 1
        if (idx >= phases.size) {
            run.requestFinish(EndReason.DONE)
            return
        }
        phase = phases[idx]
        run.phase = phase
        run.stepStatus = null
        run.events.log("gnss_phase", phase)
        when (phase) {
            "prepare" -> startPrepare()
            "ttff" -> startTtff()
            "static" -> {
                run.status = RunStatus.RUNNING
                listen(true)
                showOverlay()
            }
            else -> nextPhase()
        }
    }

    private fun startPrepare() {
        listen(true)
        val timeout = run.plan.long("prepare_timeout_s", 300) * 1000
        driver = GuideDriver(
            run,
            listOf(
                GuideStep(
                    StepSpec("gnss.place", holdMs = 0, timeoutMs = timeout, measureMs = 0),
                    R.string.gnss_place_title, R.string.gnss_place_instr, Illustration.WINDOW,
                    satisfied = { lastFix != null && Clock.elapsed() - lastFixElapsed < 3000 },
                    status = { statusLine() },
                    ok = { lastFix != null },
                    onEnd = { rec ->
                        val s = status
                        rec.measurements["sats_visible"] = s?.satelliteCount ?: 0
                        rec.measurements["sats_used"] = s?.let { st -> (0 until st.satelliteCount).count { st.usedInFix(it) } } ?: 0
                        rec.measurements["top4_cn0"] = s?.let { top4(it) }
                        rec.measurements["fix"] = lastFix != null
                        rec.measurements["location_note"] = run.plan.str("location_note", "")
                    },
                ),
            ),
        ) { records ->
            val r = records.firstOrNull()
            // 超时：留在这一步，等用户换位置后 redo，或者 next 继续。
            if (r?.outcome == StepOutcome.TIMEOUT && !run.plan.bool("continue_on_timeout", false)) {
                run.events.log("gnss_prepare_timeout", "")
                run.stepStatus = run.str(R.string.gnss_place_timeout)
                ui { h ->
                    h.panel.setStatus(run.str(R.string.gnss_place_timeout))
                    h.panel.setNextLabel(R.string.btn_continue)
                    h.panel.showButtons(skip = false, redo = true, next = true)
                }
                waitingAfterTimeout = true
            } else {
                driver = null
                ui { h -> h.panel.setInstruction(run.str(R.string.guide_can_unplug)); h.panel.cue(true) }
                nextPhase()
            }
        }.also { it.start() }
        host?.let { h -> run.main.post { driver?.attach(h) } }
    }

    private var waitingAfterTimeout = false

    override fun onCommand(cmd: String) {
        if (waitingAfterTimeout) {
            when (cmd) {
                "redo" -> { waitingAfterTimeout = false; driver?.command("redo") }
                "next", "skip" -> { waitingAfterTimeout = false; driver = null; nextPhase() }
                else -> super.onCommand(cmd)
            }
            return
        }
        if (driver?.command(cmd) != true) super.onCommand(cmd)
    }

    private fun startTtff() {
        run.status = RunStatus.RUNNING
        roundQueue = ArrayList()
        repeat(run.plan.int("cold", 5)) { roundQueue += "cold" }
        repeat(run.plan.int("warm", 5)) { roundQueue += "warm" }
        repeat(run.plan.int("hot", 5)) { roundQueue += "hot" }
        showOverlay()
        nextRound()
    }

    private fun nextRound() {
        if (roundQueue.isEmpty()) {
            nextPhase()
            return
        }
        roundKind = roundQueue.removeAt(0)
        roundIndex++
        listen(false)
        lastFix = null
        val extras = when (roundKind) {
            "cold" -> null // null 表示清除全部辅助数据
            "warm" -> Bundle().apply { putBoolean("ephemeris", true) }
            else -> Bundle.EMPTY
        }
        if (roundKind != "hot") {
            deleteOk = try {
                lm.sendExtraCommand(LocationManager.GPS_PROVIDER, "delete_aiding_data", extras)
            } catch (e: Exception) {
                run.error("delete_aiding_data", e)
                false
            }
            run.events.log("gnss_delete_aiding", "$roundKind ok=$deleteOk")
        }
        run.worker.postDelayed({
            roundSystemTtff = -1
            roundStart = Clock.elapsed()
            roundActive = true
            run.stepStatus = "$roundKind #$roundIndex"
            listen(true)
            val timeout = run.plan.long("round_timeout_s", 300) * 1000
            run.worker.postDelayed(roundTimeout, timeout)
        }, 3000)
    }

    private val roundTimeout = Runnable { endRound(false, null) }

    private fun endRound(ok: Boolean, fix: Location?) {
        if (!roundActive) return
        roundActive = false
        run.worker.removeCallbacks(roundTimeout)
        val ttff = Clock.elapsed() - roundStart
        val s = status
        val used = s?.let { st -> (0 until st.satelliteCount).count { st.usedInFix(it) } } ?: 0
        val row = JSONObject()
            .put("round", roundIndex).put("kind", roundKind).put("ok", ok)
            .put("ttffMs", if (ok) ttff else JSONObject.NULL)
            .put("ttffSystemMs", if (roundSystemTtff >= 0) roundSystemTtff else JSONObject.NULL)
            .put("satsUsed", used).put("accM", fix?.accuracy?.toDouble() ?: JSONObject.NULL)
            .put("deleteAidingOk", if (roundKind == "hot") JSONObject.NULL else (deleteOk ?: JSONObject.NULL))
        ttffRounds += row
        ttffCsv.row(listOf(roundIndex, roundKind, ok, if (ok) ttff else null, if (roundSystemTtff >= 0) roundSystemTtff else null, used, fix?.accuracy?.toDouble(), if (roundKind == "hot") null else deleteOk, roundStart))
        ttffCsv.flush()
        run.events.log("gnss_ttff", row.toString())
        run.count(if (ok) "ttff_ok" else "ttff_failed")
        run.worker.postDelayed({ nextRound() }, 5000)
    }

    private fun listen(on: Boolean) {
        if (on == listening) return
        listening = on
        if (on) lm.requestLocationUpdates(LocationManager.GPS_PROVIDER, 1000L, 0f, locListener, run.workerThread.looper)
        else lm.removeUpdates(locListener)
    }

    private fun onFix(loc: Location) {
        lastFix = loc
        lastFixElapsed = Clock.elapsed()
        if (roundActive && phase == "ttff") endRound(true, loc)
    }

    override fun tick(nowElapsed: Long) {
        val s = status
        val fix = lastFix?.takeIf { listening && nowElapsed - lastFixElapsed < 2500 }
        val hasFix = fix != null
        val visible = s?.satelliteCount ?: 0
        var used = 0
        val byConst = IntArray(6)
        var maxCn0 = Double.NaN
        var dual = false
        if (s != null) {
            for (i in 0 until s.satelliteCount) {
                val cn0 = s.getCn0DbHz(i).toDouble()
                if (maxCn0.isNaN() || cn0 > maxCn0) maxCn0 = cn0
                if (s.hasCarrierFrequencyHz(i) && s.getCarrierFrequencyHz(i) < 1.3e9f) dual = true
                if (s.usedInFix(i)) {
                    used++
                    byConst[
                        when (s.getConstellationType(i)) {
                            GnssStatus.CONSTELLATION_GPS -> 0
                            GnssStatus.CONSTELLATION_GLONASS -> 1
                            GnssStatus.CONSTELLATION_BEIDOU -> 2
                            GnssStatus.CONSTELLATION_GALILEO -> 3
                            GnssStatus.CONSTELLATION_QZSS -> 4
                            else -> 5
                        },
                    ]++
                }
            }
        }
        val t4 = s?.let { top4(it) }
        statusCsv.row(
            listOf(
                nowElapsed, phase, hasFix, fix?.latitude, fix?.longitude, fix?.altitude, fix?.accuracy?.toDouble(), fix?.speed?.toDouble(),
                visible, used, byConst[0], byConst[1], byConst[2], byConst[3], byConst[4], byConst[5], t4, maxCn0, dual,
            ),
        )
        load.row(listOf(nowElapsed, phase, hasFix, visible, used, t4))
        statusCsv.flush()
        load.flush()
        nmea.flush()
        if (phase == "static") {
            statusSeconds++
            if (hasFix) {
                fixSeconds++
                fix?.let { staticPoints += doubleArrayOf(it.latitude, it.longitude) }
                if (!hadFix && lossStart > 0) lossDurations += nowElapsed - lossStart
                hadFix = true
            } else if (hadFix) {
                hadFix = false
                fixLosses++
                lossStart = nowElapsed
                run.events.log("gnss_fix_lost", "")
            }
            t4?.let { top4History += it }
        }
        run.setCounter("sats_used", used)
        run.setCounter("has_fix", hasFix)
        if (phase == "static" || phase == "ttff") ui { h -> h.panel.setStatus(statusLine()) }
    }

    private fun top4(s: GnssStatus): Double? {
        val l = (0 until s.satelliteCount).map { s.getCn0DbHz(it).toDouble() }.filter { it > 0 }.sortedDescending().take(4)
        return if (l.isEmpty()) null else l.average()
    }

    private fun statusLine(): String {
        val s = status
        val visible = s?.satelliteCount ?: 0
        val used = s?.let { st -> (0 until st.satelliteCount).count { st.usedInFix(it) } } ?: 0
        val consts = s?.let { st ->
            (0 until st.satelliteCount).groupBy { constName(st.getConstellationType(it)) }.entries.joinToString(" ") { "${it.key}${it.value.size}" }
        } ?: ""
        val t4 = s?.let { top4(it) }?.toInt() ?: 0
        val fix = if (lastFix != null && Clock.elapsed() - lastFixElapsed < 3000) run.str(R.string.gnss_fixed) else run.str(R.string.gnss_no_fix)
        val round = if (phase == "ttff" && roundActive) " · $roundKind #$roundIndex ${(Clock.elapsed() - roundStart) / 1000}s" else ""
        return run.str(R.string.gnss_status, visible, used, t4, fix) + round + "\n" + consts
    }

    private fun constName(t: Int) = when (t) {
        GnssStatus.CONSTELLATION_GPS -> "G"
        GnssStatus.CONSTELLATION_GLONASS -> "R"
        GnssStatus.CONSTELLATION_BEIDOU -> "C"
        GnssStatus.CONSTELLATION_GALILEO -> "E"
        GnssStatus.CONSTELLATION_QZSS -> "J"
        GnssStatus.CONSTELLATION_SBAS -> "S"
        GnssStatus.CONSTELLATION_IRNSS -> "I"
        else -> "?"
    }

    override fun stop() {
        driver?.stop()
        run.worker.removeCallbacks(roundTimeout)
        listen(false)
        lm.unregisterGnssStatusCallback(statusCallback)
        lm.removeNmeaListener(nmeaListener)
        try {
            lm.unregisterGnssMeasurementsCallback(measListener)
        } catch (_: Exception) {
        }
        nmea.flush()
    }

    override fun attachUi(host: GuideHost) {
        this.host = host
        val d = driver
        if (d != null && d.isRunning) d.attach(host) else showOverlay()
    }

    override fun detachUi() {
        driver?.detach()
        host = null
    }

    private fun showOverlay() {
        ui { h ->
            h.panel.reset()
            h.panel.setTitle(run.str(if (phase == "ttff") R.string.gnss_ttff_title else R.string.gnss_static_title))
            h.panel.setInstruction(run.str(R.string.guide_can_unplug))
            h.panel.illustration.kind = Illustration.WINDOW
        }
    }

    private fun ui(block: (GuideHost) -> Unit) {
        val h = host ?: return
        run.main.post { if (host === h) block(h) }
    }

    override fun result(): JSONObject {
        val o = JSONObject().put("phases", JSONArray(phases))
        o.put("ttffRounds", JSONArray(ttffRounds))
        for (kind in listOf("cold", "warm", "hot")) {
            val ok = ttffRounds.filter { it.optString("kind") == kind && it.optBoolean("ok") }.map { it.optDouble("ttffMs") }
            val failed = ttffRounds.count { it.optString("kind") == kind && !it.optBoolean("ok") }
            if (ok.isEmpty() && failed == 0) continue
            o.put(
                "ttff_$kind",
                JSONObject().put("ok", ok.size).put("failed", failed)
                    .put("medianMs", Stats.median(ok).let { if (it.isNaN()) JSONObject.NULL else it })
                    .put("p90Ms", Stats.percentile(ok, 0.9).let { if (it.isNaN()) JSONObject.NULL else it })
                    .put("maxMs", ok.maxOrNull() ?: JSONObject.NULL),
            )
        }
        if (statusSeconds > 0) {
            o.put("static", JSONObject()
                .put("seconds", statusSeconds)
                .put("fixSeconds", fixSeconds)
                .put("fixRate", fixSeconds.toDouble() / statusSeconds)
                .put("fixLosses", fixLosses)
                .put("lossDurationsMs", JSONArray(lossDurations))
                .put("cep50M", spread(0.5) ?: JSONObject.NULL)
                .put("cep95M", spread(0.95) ?: JSONObject.NULL)
                .put("top4Cn0Mean", Stats.mean(top4History).let { if (it.isNaN()) JSONObject.NULL else it }))
        }
        o.put("rawMeasurementsSupported", measurementsSupported ?: JSONObject.NULL)
        o.put("rawMeasurementEvents", measurementEvents)
        return o
    }

    /** 以平均位置为中心，q 比例的点所在半径（米，局部平面近似）。 */
    private fun spread(q: Double): Double? {
        if (staticPoints.size < 10) return null
        val lat0 = staticPoints.map { it[0] }.average()
        val lon0 = staticPoints.map { it[1] }.average()
        val mPerDegLat = 111_320.0
        val mPerDegLon = 111_320.0 * kotlin.math.cos(Math.toRadians(lat0))
        val d = staticPoints.map { p ->
            val dy = (p[0] - lat0) * mPerDegLat
            val dx = (p[1] - lon0) * mPerDegLon
            kotlin.math.sqrt(dx * dx + dy * dy)
        }
        return Stats.percentile(d, q).takeIf { !it.isNaN() && abs(it) < 1e7 }
    }
}
