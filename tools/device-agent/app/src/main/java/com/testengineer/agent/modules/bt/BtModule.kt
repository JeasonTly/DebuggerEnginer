package com.testengineer.agent.modules.bt

import android.annotation.SuppressLint
import android.bluetooth.BluetoothA2dp
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothHeadset
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Build
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.modules.AgentModule
import com.testengineer.agent.modules.media.ToneTrack
import org.json.JSONArray
import org.json.JSONObject

/**
 * 蓝牙。mode=scan：周期性 BLE 扫描（设备数、目标信号、失败码）；
 * mode=connect：监听目标设备（已配对）的 ACL / A2DP / 耳机连接状态，记录断开和恢复耗时，可同时播放音频（play_audio）；
 * mode=both：两者都做。plan：target（MAC），scan_s，scan_interval_s，play_audio。
 * 编码格式由运行器用 dumpsys bluetooth_manager 获取，APK 不做。
 */
@SuppressLint("MissingPermission")
class BtModule(run: AgentRun) : AgentModule(run) {
    private val mode = run.plan.str("mode", "scan")
    private val target = run.plan.str("target", "").uppercase()
    private val scanMs = run.plan.long("scan_s", 10).coerceIn(2, 120) * 1000
    private val scanInterval = run.plan.long("scan_interval_s", 30).coerceAtLeast(5) * 1000
    private val adapter: BluetoothAdapter? = run.context.getSystemService(BluetoothManager::class.java)?.adapter
    private lateinit var load: CsvLog
    private lateinit var scanCsv: CsvLog
    private lateinit var devCsv: CsvLog
    /** 这一轮扫描里每个设备的最新信息：地址 -> (名称, 最强信号, 是否已配对, 可连接)。 */
    private val found = HashMap<String, Found>()

    private class Found(var name: String, var rssi: Int, val bonded: Boolean, var connectable: Boolean?, var hits: Int)
    private var tone: ToneTrack? = null

    private var scanning = false
    private var scanStart = 0L
    private var lastScanAt = 0L
    private val seen = HashSet<String>()
    private var targetRssi: Int? = null
    private var lastDevices = 0
    private var lastTargetRssi: Int? = null
    private var scanFails = 0
    private var scans = 0
    private val deviceCounts = ArrayList<Double>()

    @Volatile private var aclConnected: Boolean? = null
    @Volatile private var a2dpConnected: Boolean? = null
    @Volatile private var headsetConnected: Boolean? = null
    private var disconnectAt = 0L
    private var disconnects = 0
    private val recoveries = ArrayList<Long>()
    private var underrunBase = 0

    private val scanCb = object : ScanCallback() {
        override fun onScanResult(callbackType: Int, result: ScanResult) {
            seen += result.device.address
            val addr = result.device.address
            val name = runCatching { result.device.name }.getOrNull() ?: result.scanRecord?.deviceName ?: ""
            val connectable = if (Build.VERSION.SDK_INT >= 26) result.isConnectable else null
            // 扫描回调在主线程，汇总在工作线程，需要加锁。
            synchronized(found) {
                val f = found[addr]
                if (f == null) {
                    val bonded = runCatching { result.device.bondState == BluetoothDevice.BOND_BONDED }.getOrDefault(false)
                    found[addr] = Found(name, result.rssi, bonded, connectable, 1)
                } else {
                    if (f.name.isEmpty() && name.isNotEmpty()) f.name = name
                    if (result.rssi > f.rssi) f.rssi = result.rssi
                    if (connectable != null) f.connectable = connectable
                    f.hits++
                }
            }
            if (target.isNotEmpty() && result.device.address.equals(target, true)) targetRssi = result.rssi
        }

        override fun onBatchScanResults(results: MutableList<ScanResult>) = results.forEach { onScanResult(0, it) }

        override fun onScanFailed(errorCode: Int) {
            scanFails++
            run.count("bt_scan_failed")
            run.events.log("bt_scan_failed", errorCode.toString())
        }
    }

    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val dev: BluetoothDevice? = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE, BluetoothDevice::class.java)
            else @Suppress("DEPRECATION") intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE)
            when (intent.action) {
                BluetoothAdapter.ACTION_STATE_CHANGED -> run.events.log("bt_adapter_state", intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, -1).toString())
                BluetoothDevice.ACTION_ACL_CONNECTED, BluetoothDevice.ACTION_ACL_DISCONNECTED -> {
                    if (!isTarget(dev)) return
                    val up = intent.action == BluetoothDevice.ACTION_ACL_CONNECTED
                    aclConnected = up
                    run.events.log(if (up) "bt_acl_connected" else "bt_acl_disconnected", dev?.address ?: "")
                    onLinkChange()
                }
                BluetoothA2dp.ACTION_CONNECTION_STATE_CHANGED, BluetoothHeadset.ACTION_CONNECTION_STATE_CHANGED -> {
                    if (!isTarget(dev)) return
                    val st = intent.getIntExtra(BluetoothProfile.EXTRA_STATE, -1)
                    val up = st == BluetoothProfile.STATE_CONNECTED
                    val profile = if (intent.action == BluetoothA2dp.ACTION_CONNECTION_STATE_CHANGED) "a2dp" else "headset"
                    if (profile == "a2dp") a2dpConnected = up else headsetConnected = up
                    run.events.log("bt_${profile}_state", "$st ${dev?.address ?: ""}")
                    onLinkChange()
                }
            }
        }
    }

    private fun isTarget(dev: BluetoothDevice?) = target.isEmpty() || dev?.address.equals(target, true)

    /** 以"任一连接存在"作为在线；从在线变为全部断开记一次断开，恢复时记耗时。 */
    private var online: Boolean? = null

    private fun onLinkChange() {
        val now = Clock.elapsed()
        val isOnline = aclConnected == true || a2dpConnected == true || headsetConnected == true
        val was = online
        online = isOnline
        if (was == true && !isOnline) {
            disconnects++
            disconnectAt = now
            run.count("bt_disconnects")
        } else if (was == false && isOnline && disconnectAt > 0) {
            recoveries += now - disconnectAt
            run.events.log("bt_recovered", "after_ms=${now - disconnectAt}")
            disconnectAt = 0
        }
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "adapter_on", "scanning", "target_online", "acl", "a2dp", "headset", "scan_devices", "target_rssi_dbm", "underruns"))
        scanCsv = CsvLog(run.files, "bt-scan.csv", listOf("elapsed_ms", "duration_ms", "devices", "target_rssi_dbm"))
        devCsv = CsvLog(run.files, "bt-devices.csv", listOf("elapsed_ms", "address", "name", "rssi_dbm", "bonded", "connectable", "hits"))
        if (adapter == null) {
            run.lastError = "no bluetooth adapter"
            run.events.log("bt_no_adapter", "")
        }
        run.events.log("bt_adapter", "enabled=${adapter?.isEnabled}")
        val f = IntentFilter().apply {
            addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
            addAction(BluetoothDevice.ACTION_ACL_CONNECTED)
            addAction(BluetoothDevice.ACTION_ACL_DISCONNECTED)
            addAction(BluetoothA2dp.ACTION_CONNECTION_STATE_CHANGED)
            addAction(BluetoothHeadset.ACTION_CONNECTION_STATE_CHANGED)
        }
        if (Build.VERSION.SDK_INT >= 33) run.context.registerReceiver(receiver, f, null, run.worker, Context.RECEIVER_EXPORTED)
        else run.context.registerReceiver(receiver, f, null, run.worker)
        if (mode != "scan") {
            if (target.isEmpty()) run.events.log("bt_no_target", "")
            queryInitialState()
            if (run.plan.bool("play_audio", true)) {
                tone = ToneTrack(volume = run.plan.double("volume", 0.3).toFloat()).also { it.start() }
            }
        }
        run.status = RunStatus.RUNNING
    }

    private fun queryInitialState() {
        val a = adapter ?: return
        val dev = a.bondedDevices?.firstOrNull { it.address.equals(target, true) }
        if (dev == null && target.isNotEmpty()) run.events.log("bt_target_not_bonded", target)
        for ((profile, setter) in listOf<Pair<Int, (Boolean) -> Unit>>(BluetoothProfile.A2DP to { v -> a2dpConnected = v }, BluetoothProfile.HEADSET to { v -> headsetConnected = v })) {
            a.getProfileProxy(run.context, object : BluetoothProfile.ServiceListener {
                override fun onServiceConnected(p: Int, proxy: BluetoothProfile) {
                    val connected = proxy.connectedDevices.any { target.isEmpty() || it.address.equals(target, true) }
                    run.worker.post {
                        setter(connected)
                        run.events.log("bt_initial", "profile=$p connected=$connected")
                        onLinkChange()
                    }
                    a.closeProfileProxy(p, proxy)
                }

                override fun onServiceDisconnected(p: Int) {}
            }, profile)
        }
    }

    override fun tick(nowElapsed: Long) {
        val a = adapter
        if (mode != "connect" && a != null && a.isEnabled) {
            val scanner = a.bluetoothLeScanner
            if (!scanning && nowElapsed - lastScanAt >= scanInterval && scanner != null) {
                seen.clear()
                synchronized(found) { found.clear() }
                targetRssi = null
                scanStart = nowElapsed
                lastScanAt = nowElapsed
                try {
                    scanner.startScan(null, ScanSettings.Builder().setScanMode(ScanSettings.SCAN_MODE_LOW_LATENCY).build(), scanCb)
                    scanning = true
                    scans++
                } catch (e: Exception) {
                    run.error("bt_scan", e)
                    scanFails++
                }
            } else if (scanning && nowElapsed - scanStart >= scanMs) {
                try { scanner?.stopScan(scanCb) } catch (_: Exception) {}
                scanning = false
                lastDevices = seen.size
                lastTargetRssi = targetRssi
                deviceCounts += seen.size.toDouble()
                scanCsv.row(listOf(nowElapsed, nowElapsed - scanStart, seen.size, targetRssi))
                scanCsv.flush()
                // 每个设备一行（本轮最强信号），电脑端按地址汇总。
                val snapshot = synchronized(found) { found.toList() }
                for ((addr, f) in snapshot) devCsv.row(listOf(nowElapsed, addr, f.name, f.rssi, f.bonded, f.connectable, f.hits))
                devCsv.flush()
            }
        }
        val underruns = (tone?.underruns ?: 0) - underrunBase
        load.row(listOf(nowElapsed, a?.isEnabled == true, scanning, online, aclConnected, a2dpConnected, headsetConnected, lastDevices, lastTargetRssi, underruns))
        load.flush()
        run.setCounter("underruns", underruns)
        run.setCounter("scan_devices", lastDevices)
    }

    override fun stop() {
        if (scanning) try { adapter?.bluetoothLeScanner?.stopScan(scanCb) } catch (_: Exception) {}
        try { run.context.unregisterReceiver(receiver) } catch (_: Exception) {}
        tone?.stop()
    }

    override fun result(): JSONObject = JSONObject()
        .put("mode", mode)
        .put("target", target)
        .put("scans", scans)
        .put("scanFails", scanFails)
        .put("devicesMedian", Stats.median(deviceCounts).let { if (it.isNaN()) JSONObject.NULL else it })
        .put("disconnects", disconnects)
        .put("recoveriesMs", JSONArray(recoveries))
        .put("underruns", tone?.underruns ?: JSONObject.NULL)
}
