package com.testengineer.agent.modules.wifi

import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.Build
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.modules.AgentModule
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.net.ConnectException
import java.net.HttpURLConnection
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URL
import java.util.concurrent.Executors

/**
 * Wi-Fi：NetworkCallback 记录断开/恢复的准确时间；每秒记录信号、连接速率、频段信道、Wi-Fi 标准；
 * 可选扫描、TCP 连接延迟（不依赖 ping）、吞吐量（本机电脑 TCP 服务端，或指定 HTTP 地址只测下行）。
 *
 * plan：scan(bool) scan_interval_s；latency(bool) latency_interval_s latency_targets["host:port"]；
 * throughput=none|pc|url，pc_host pc_port，url，tp_interval_s，tp_duration_s。
 */
@SuppressLint("MissingPermission")
class WifiModule(run: AgentRun) : AgentModule(run) {
    private val cm = run.context.getSystemService(ConnectivityManager::class.java)
    private val wm = run.context.applicationContext.getSystemService(WifiManager::class.java)
    private val io = Executors.newSingleThreadExecutor()
    private lateinit var load: CsvLog
    private lateinit var scanCsv: CsvLog
    private lateinit var latencyCsv: CsvLog
    private lateinit var tpCsv: CsvLog
    private lateinit var apCsv: CsvLog

    @Volatile private var network: Network? = null
    @Volatile private var caps: NetworkCapabilities? = null
    @Volatile private var link: LinkProperties? = null
    @Volatile private var info: WifiInfo? = null
    private var lostAt = 0L
    private var disconnects = 0
    private val recoveries = ArrayList<Long>()
    private val rssiHistory = ArrayList<Double>()
    private val latencies = ArrayList<Double>()
    private var latencyFails = 0
    private val tpUp = ArrayList<Double>()
    private val tpDown = ArrayList<Double>()
    private var scans = 0
    private var scanFails = 0
    private var lastScanAt = 0L
    private var lastLatencyAt = 0L
    private var lastTpAt = 0L
    @Volatile private var tpBusy = false

    private val scanInterval = run.plan.long("scan_interval_s", 30).coerceAtLeast(5) * 1000
    private val latencyInterval = run.plan.long("latency_interval_s", 10).coerceAtLeast(1) * 1000
    private val tpInterval = run.plan.long("tp_interval_s", 600).coerceAtLeast(30) * 1000
    private val tpDuration = run.plan.long("tp_duration_s", 10).coerceIn(2, 120) * 1000

    private val callback: ConnectivityManager.NetworkCallback = if (Build.VERSION.SDK_INT >= 31) Callback(ConnectivityManager.NetworkCallback.FLAG_INCLUDE_LOCATION_INFO) else Callback()

    /** API 31 起要带 FLAG_INCLUDE_LOCATION_INFO 才能拿到 SSID/BSSID。 */
    private inner class Callback : ConnectivityManager.NetworkCallback {
        constructor() : super()

        @androidx.annotation.RequiresApi(31)
        constructor(flags: Int) : super(flags)

        override fun onAvailable(n: Network) {
            network = n
            val now = Clock.elapsed()
            if (lostAt > 0) {
                recoveries += now - lostAt
                run.events.log("wifi_recovered", "after_ms=${now - lostAt}")
                lostAt = 0
            } else {
                run.events.log("wifi_available", "")
            }
        }

        override fun onLost(n: Network) {
            if (network == n) network = null
            disconnects++
            lostAt = Clock.elapsed()
            run.count("wifi_disconnects")
            run.events.log("wifi_lost", "")
        }

        override fun onCapabilitiesChanged(n: Network, nc: NetworkCapabilities) {
            caps = nc
            if (Build.VERSION.SDK_INT >= 29) (nc.transportInfo as? WifiInfo)?.let { info = it }
        }

        override fun onLinkPropertiesChanged(n: Network, lp: LinkProperties) {
            val old = link
            link = lp
            if (old != null && old.linkAddresses != lp.linkAddresses) run.events.log("wifi_link_changed", lp.linkAddresses.joinToString(" "))
        }
    }

    private val scanReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val ok = intent.getBooleanExtra(WifiManager.EXTRA_RESULTS_UPDATED, false)
            val results = try { wm.scanResults } catch (_: SecurityException) { emptyList() }
            val bssid = currentInfo()?.bssid
            val target = results.firstOrNull { it.BSSID == bssid }
            scanCsv.row(listOf(Clock.elapsed(), ok, results.size, results.count { it.frequency in 2400..2500 }, results.count { it.frequency in 4900..5900 }, results.count { it.frequency > 5925 }, target?.level))
            scanCsv.flush()
            if (!ok) scanFails++
            // 每个热点一行：SSID、BSSID（MAC）、信号、频率、信道、加密方式。电脑端按 BSSID 汇总。
            if (ok) {
                val now = Clock.elapsed()
                for (ap in results) {
                    @Suppress("DEPRECATION")
                    val ssid = ap.SSID ?: ""
                    apCsv.row(listOf(now, ssid, ap.BSSID ?: "", ap.level, ap.frequency, channelOf(ap.frequency), security(ap.capabilities ?: ""), ap.BSSID == bssid))
                }
                apCsv.flush()
            }
        }
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "connected", "rssi_dbm", "tx_mbps", "rx_mbps", "link_mbps", "freq_mhz", "channel", "standard", "ssid", "bssid", "validated"))
        scanCsv = CsvLog(run.files, "wifi-scan.csv", listOf("elapsed_ms", "updated", "aps", "aps_24g", "aps_5g", "aps_6g", "target_rssi_dbm"))
        latencyCsv = CsvLog(run.files, "wifi-latency.csv", listOf("elapsed_ms", "target", "ok", "ms", "error"))
        apCsv = CsvLog(run.files, "wifi-aps.csv", listOf("elapsed_ms", "ssid", "bssid", "rssi_dbm", "freq_mhz", "channel", "security", "connected"))
        tpCsv = CsvLog(run.files, "wifi-throughput.csv", listOf("elapsed_ms", "mode", "direction", "ok", "mbps", "bytes", "duration_ms", "error"))
        val req = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build()
        cm.registerNetworkCallback(req, callback, run.worker)
        if (run.plan.bool("scan", true)) {
            if (Build.VERSION.SDK_INT >= 33) run.context.registerReceiver(scanReceiver, IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION), null, run.worker, Context.RECEIVER_NOT_EXPORTED)
            else run.context.registerReceiver(scanReceiver, IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION), null, run.worker)
        }
        run.status = RunStatus.RUNNING
        run.events.log("wifi_enabled", wm.isWifiEnabled.toString())
    }

    @Suppress("DEPRECATION")
    private fun currentInfo(): WifiInfo? = info ?: wm.connectionInfo

    override fun tick(nowElapsed: Long) {
        val n = network
        val wi = currentInfo()
        val connected = n != null
        val freq = wi?.frequency ?: -1
        val rssi = if (connected) wi?.rssi else null
        val standard = if (Build.VERSION.SDK_INT >= 30 && wi != null && connected) standardName(wi.wifiStandard) else ""
        val ssid = if (connected) wi?.ssid?.trim('"')?.takeIf { it != UNKNOWN_SSID } ?: "" else ""
        load.row(
            listOf(
                nowElapsed, connected, rssi,
                if (Build.VERSION.SDK_INT >= 29 && connected) wi?.txLinkSpeedMbps else null,
                if (Build.VERSION.SDK_INT >= 29 && connected) wi?.rxLinkSpeedMbps else null,
                if (connected) wi?.linkSpeed else null,
                if (connected) freq else null, if (connected) channelOf(freq) else null, standard,
                ssid, if (connected) wi?.bssid?.takeIf { it != "02:00:00:00:00:00" } ?: "" else "",
                caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) == true,
            ),
        )
        load.flush()
        rssi?.let { rssiHistory += it.toDouble(); run.setCounter("rssi", it) }
        run.setCounter("connected", connected)

        if (run.plan.bool("scan", true) && nowElapsed - lastScanAt >= scanInterval) {
            lastScanAt = nowElapsed
            @Suppress("DEPRECATION")
            val ok = wm.startScan()
            scans++
            if (!ok) {
                scanFails++
                run.events.log("wifi_scan_rejected", "")
            }
        }
        if (run.plan.bool("latency", true) && n != null && nowElapsed - lastLatencyAt >= latencyInterval) {
            lastLatencyAt = nowElapsed
            val targets = ArrayList<String>()
            gateway()?.let { targets += "$it:80" }
            targets += run.plan.strList("latency_targets")
            io.execute { targets.forEach { t -> repeat(3) { measureLatency(n, t) } } }
        }
        val tpMode = run.plan.str("throughput", "none")
        if (tpMode != "none" && n != null && !tpBusy && (lastTpAt == 0L || nowElapsed - lastTpAt >= tpInterval)) {
            lastTpAt = nowElapsed
            tpBusy = true
            io.execute {
                try {
                    if (tpMode == "pc") throughputPc(n) else throughputUrl(n)
                } finally {
                    tpBusy = false
                }
            }
        }
    }

    private fun gateway(): String? = link?.routes?.firstOrNull { it.isDefaultRoute && it.gateway != null }?.gateway?.hostAddress

    /** TCP 连接耗时：连上或被拒绝（RST）都算一次往返；超时或其他错误算失败。 */
    private fun measureLatency(n: Network, target: String) {
        val host = target.substringBeforeLast(':')
        val port = target.substringAfterLast(':').toIntOrNull() ?: 80
        val t0 = System.nanoTime()
        var ok = false
        var err = ""
        try {
            n.socketFactory.createSocket().use { s ->
                s.connect(InetSocketAddress(host, port), 2000)
                ok = true
            }
        } catch (e: ConnectException) {
            ok = e.message?.contains("ECONNREFUSED") == true
            err = if (ok) "refused" else (e.message ?: "connect")
        } catch (e: Exception) {
            err = e.javaClass.simpleName
        }
        val ms = (System.nanoTime() - t0) / 1e6
        synchronized(latencies) { if (ok) latencies += ms else latencyFails++ }
        run.worker.post {
            latencyCsv.row(listOf(Clock.elapsed(), target, ok, if (ok) ms else null, err))
            latencyCsv.flush()
        }
    }

    /**
     * 本机电脑模式。协议（TestEngineer 的 ThroughputServer 实现服务端）：
     * 客户端发一行 `TE-TP1 UP <ms>` 后连续发送数据 <ms> 毫秒，然后关闭写方向，服务端回一行 `OK <bytes>`；
     * 再建新连接发 `TE-TP1 DOWN <ms>`，服务端连续发送 <ms> 毫秒后关闭。
     */
    private fun throughputPc(n: Network) {
        val host = run.plan.str("pc_host", "")
        val port = run.plan.int("pc_port", 52100)
        if (host.isEmpty()) {
            recordTp("pc", "up", false, 0, 0, "no pc_host")
            return
        }
        runCatching {
            n.socketFactory.createSocket().use { s ->
                s.connect(InetSocketAddress(host, port), 5000)
                s.soTimeout = (tpDuration + 10_000).toInt()
                val out = s.getOutputStream()
                out.write("TE-TP1 UP $tpDuration\n".toByteArray())
                val (bytes, ms) = pump(out, tpDuration)
                s.shutdownOutput()
                s.getInputStream().bufferedReader().readLine()
                recordTp("pc", "up", true, bytes, ms, "")
            }
        }.onFailure { recordTp("pc", "up", false, 0, 0, it.javaClass.simpleName + ": " + it.message) }
        runCatching {
            n.socketFactory.createSocket().use { s ->
                s.connect(InetSocketAddress(host, port), 5000)
                s.soTimeout = 10_000
                s.getOutputStream().write("TE-TP1 DOWN $tpDuration\n".toByteArray())
                val (bytes, ms) = drain(s.getInputStream(), tpDuration + 5000)
                recordTp("pc", "down", true, bytes, ms, "")
            }
        }.onFailure { recordTp("pc", "down", false, 0, 0, it.javaClass.simpleName + ": " + it.message) }
    }

    private fun throughputUrl(n: Network) {
        val url = run.plan.str("url", "")
        if (url.isEmpty()) {
            recordTp("url", "down", false, 0, 0, "no url")
            return
        }
        runCatching {
            val c = n.openConnection(URL(url)) as HttpURLConnection
            c.connectTimeout = 5000
            c.readTimeout = 10_000
            c.useCaches = false
            try {
                val (bytes, ms) = drain(c.inputStream, tpDuration)
                recordTp("url", "down", true, bytes, ms, "")
            } finally {
                c.disconnect()
            }
        }.onFailure { recordTp("url", "down", false, 0, 0, it.javaClass.simpleName + ": " + it.message) }
    }

    private fun pump(out: OutputStream, durMs: Long): Pair<Long, Long> {
        val buf = ByteArray(64 * 1024)
        val t0 = Clock.elapsed()
        var bytes = 0L
        while (Clock.elapsed() - t0 < durMs) {
            out.write(buf)
            bytes += buf.size
        }
        out.flush()
        return bytes to (Clock.elapsed() - t0)
    }

    private fun drain(input: InputStream, durMs: Long): Pair<Long, Long> {
        val buf = ByteArray(64 * 1024)
        val t0 = Clock.elapsed()
        var bytes = 0L
        while (Clock.elapsed() - t0 < durMs) {
            val r = input.read(buf)
            if (r < 0) break
            bytes += r
        }
        return bytes to (Clock.elapsed() - t0)
    }

    private fun recordTp(mode: String, dir: String, ok: Boolean, bytes: Long, ms: Long, err: String) {
        val mbps = if (ok && ms > 0) bytes * 8.0 / ms / 1000.0 else null
        if (mbps != null) synchronized(tpUp) { if (dir == "up") tpUp += mbps else tpDown += mbps }
        run.worker.post {
            tpCsv.row(listOf(Clock.elapsed(), mode, dir, ok, mbps, bytes, ms, err))
            tpCsv.flush()
        }
        run.events.log("wifi_throughput", "$mode $dir ok=$ok mbps=$mbps $err")
    }

    override fun stop() {
        try { cm.unregisterNetworkCallback(callback) } catch (_: Exception) {}
        try { run.context.unregisterReceiver(scanReceiver) } catch (_: Exception) {}
        io.shutdownNow()
    }

    override fun result(): JSONObject {
        val lat = synchronized(latencies) { latencies.toList() }
        return JSONObject()
            .put("disconnects", disconnects)
            .put("recoveriesMs", org.json.JSONArray(recoveries))
            .put("rssiMean", Stats.mean(rssiHistory).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("rssiMin", rssiHistory.minOrNull() ?: JSONObject.NULL)
            .put("latencyCount", lat.size)
            .put("latencyFails", latencyFails)
            .put("latencyP50Ms", Stats.percentile(lat, 0.5).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("latencyP95Ms", Stats.percentile(lat, 0.95).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("scans", scans)
            .put("scanFails", scanFails)
            .put("throughputUpMbpsMedian", Stats.median(tpUp).let { if (it.isNaN()) JSONObject.NULL else it })
            .put("throughputDownMbpsMedian", Stats.median(tpDown).let { if (it.isNaN()) JSONObject.NULL else it })
    }

    companion object {
        /** 与 WifiManager.UNKNOWN_SSID（API 30+）相同的字面值，低版本同样返回它。 */
        private const val UNKNOWN_SSID = "<unknown ssid>"
        fun channelOf(freq: Int): Int? = when {
            freq == 2484 -> 14
            freq in 2412..2472 -> (freq - 2407) / 5
            freq in 5000..5895 -> (freq - 5000) / 5
            freq in 5955..7115 -> (freq - 5950) / 5
            else -> null
        }

        /** 从 capabilities（如 "[WPA2-PSK-CCMP][ESS]"）提取加密方式。 */
        fun security(caps: String): String {
            val parts = ArrayList<String>()
            if (caps.contains("WPA3") || caps.contains("SAE")) parts += "WPA3"
            if (caps.contains("WPA2") || caps.contains("RSN")) parts += "WPA2"
            if (caps.contains("WPA-")) parts += "WPA"
            if (caps.contains("WEP")) parts += "WEP"
            if (caps.contains("EAP")) parts += "EAP"
            if (caps.contains("OWE")) parts += "OWE"
            return if (parts.isEmpty()) "open" else parts.distinct().joinToString("/")
        }

        fun standardName(s: Int): String = when (s) {
            1 -> "legacy"
            4 -> "11n"
            5 -> "11ac"
            6 -> "11ax"
            7 -> "11ad"
            8 -> "11be"
            else -> "unknown"
        }
    }
}
