package com.testengineer.agent

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.EndReason
import com.testengineer.agent.core.Json
import com.testengineer.agent.core.L10n
import com.testengineer.agent.core.ModuleBatch
import com.testengineer.agent.core.ModuleSpec
import com.testengineer.agent.core.Plan
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunFiles
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.modules.AgentModule
import org.json.JSONObject
import java.io.File

/**
 * 前台服务：模块生命周期、截止时间、心跳、stop 文件、wake lock。
 * 同一时间只跑一个运行，这一轮里的多个模块一起跑。新的运行会先结束旧的。
 */
class AgentService : Service() {
    private class Slot(val name: String, val run: AgentRun, val files: RunFiles, val module: AgentModule)

    private var run: AgentRun? = null
    private val slots = ArrayList<Slot>()
    private var wakeLock: PowerManager.WakeLock? = null
    @Volatile private var finishing = false

    private val tickRunnable = object : Runnable {
        override fun run() {
            val r = run ?: return
            if (finishing) return
            val now = Clock.elapsed()
            for (slot in slots.toList()) {
                slot.run.worker.post {
                    try {
                        slot.module.tick(now)
                    } catch (e: Exception) {
                        r.error("tick", e)
                        r.count("tick_errors")
                    }
                }
            }
            try {
                r.writeState()
            } catch (e: Exception) {
                r.lastError = "state: ${e.message}"
            }
            when {
                r.deadlineElapsedMs > 0 && now >= r.deadlineElapsedMs -> finish(EndReason.DEADLINE)
                r.files.exists(Protocol.STOP_FILE) -> finish(EndReason.STOP_FILE)
                else -> r.worker.postDelayed(this, TICK_MS - (Clock.elapsed() - now).coerceIn(0, TICK_MS - 50))
            }
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        instance = this
        ensureChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent == null || intent.action != ACTION_START) {
            if (run == null) stopSelf()
            return START_NOT_STICKY
        }
        val runId = Protocol.sanitizeRunId(intent.getStringExtra(Protocol.EXTRA_RUN_ID)) ?: "manual-" + System.currentTimeMillis()
        val specs = ModuleBatch.fromJson(intent.getStringExtra(EXTRA_MODULES_JSON)).ifEmpty {
            listOf(ModuleSpec(intent.getStringExtra(Protocol.EXTRA_MODULE) ?: "idle", Plan.parse(intent.getStringExtra(EXTRA_PLAN_JSON))))
        }
        val moduleName = specs.joinToString(",") { it.name }
        val deadline = intent.getLongExtra(Protocol.EXTRA_DEADLINE, 0L)
        val lang = L10n.normalize(intent.getStringExtra(Protocol.EXTRA_LANG) ?: L10n.saved(this))

        // 先进前台，startForegroundService 之后 5 秒内必须调用。
        val types = ModuleTypes.combine(specs)
        goForeground(moduleName, lang, types)

        val old = run
        if (old != null) {
            if (old.runId == runId && !finishing) {
                old.events.log("start_repeated", moduleName)
                return START_NOT_STICKY
            }
            finishNow(EndReason.SUPERSEDED)
        }
        startRun(runId, specs, deadline, lang)
        return START_NOT_STICKY
    }

    private fun startRun(runId: String, specs: List<ModuleSpec>, deadline: Long, lang: String) {
        finishing = false
        slots.clear()
        val names = specs.joinToString(",") { it.name }
        val files = RunFiles(File(runsRoot(this), runId))
        files.delete(Protocol.STOP_FILE)
        files.delete(Protocol.RESULT_FILE)
        val plan = specs.first().plan
        val r = AgentRun(this, runId, names, plan, deadline, lang, files)
        run = r
        r.finishRequest = { reason -> finish(reason) }
        r.events.log("agent_start", "module=$names protocol=${Protocol.VERSION} version=${BuildConfigInfo.versionName(this)} sdk=${Build.VERSION.SDK_INT}")
        // epoch_ms 是手机的墙钟时间，电脑端用它把开机毫秒换成年月日时分秒。
        r.events.log("clock", "elapsed=${Clock.elapsed()} uptime=${Clock.uptimeMs()} epoch_ms=${System.currentTimeMillis()}")
        r.events.log("plan", ModuleBatch.toJson(specs))
        files.atomicWrite("plan.json", ModuleBatch.toJson(specs))
        acquireWakeLock(deadline)
        r.writeState()

        r.worker.post {
            val started = HashSet<String>()
            for (spec in specs) {
                val clash = ModuleConflicts.blockedBy(spec, started)
                if (clash != null) {
                    // 相机硬件只能被一个会话独占：后选的模块不启动，原因写进事件和结果。
                    r.events.log("module_conflict", "${spec.name} skipped: ${clash}")
                    r.lastError = "module_conflict: ${spec.name} / ${clash}"
                    continue
                }
                started += spec.name
                try {
                    val childFiles = RunFiles(files.dir, "agent-load-${spec.name}.csv")
                    val child = AgentRun(this, runId, spec.name, spec.plan, deadline, lang, childFiles, r.events)
                    child.finishRequest = { reason -> finish(reason) }
                    val m = ModuleRegistry.create(spec.name, child)
                    val latch = java.util.concurrent.CountDownLatch(1)
                    child.worker.post {
                        try {
                            m.start()
                        } catch (e: Throwable) {
                            r.error("start", e)
                        } finally {
                            latch.countDown()
                        }
                    }
                    latch.await(20, java.util.concurrent.TimeUnit.SECONDS)
                    slots.add(Slot(spec.name, child, childFiles, m))
                } catch (e: Throwable) {
                    r.error("start", e)
                }
            }
            if (slots.isEmpty()) {
                finish(EndReason.ERROR)
                return@post
            }
            if (r.status == RunStatus.STARTING) r.status = RunStatus.RUNNING
            r.writeState()
            r.main.post { uiListener?.invoke(r.runId) }
            r.worker.postDelayed(tickRunnable, TICK_MS)
        }
    }

    /** 可以在任何线程调用；实际收尾在工作线程上做。 */
    fun finish(reason: String) {
        val r = run ?: return
        if (finishing) return
        finishing = true
        r.worker.removeCallbacks(tickRunnable)
        r.worker.post { finishOnWorker(r, reason) }
    }

    /** 同步收尾，用于被新运行替换时。 */
    private fun finishNow(reason: String) {
        val r = run ?: return
        if (!finishing) {
            finishing = true
            r.worker.removeCallbacks(tickRunnable)
        }
        val done = java.util.concurrent.CountDownLatch(1)
        r.worker.post {
            finishOnWorker(r, reason, stopService = false)
            done.countDown()
        }
        done.await(15, java.util.concurrent.TimeUnit.SECONDS)
    }

    private fun finishOnWorker(r: AgentRun, reason: String, stopService: Boolean = true) {
        if (run !== r) return
        r.status = RunStatus.FINISHING
        r.events.log("finish", reason)
        try {
            r.writeState()
        } catch (_: Exception) {
        }
        val summaries = org.json.JSONArray()
        val flat = JSONObject()
        for (slot in slots.toList()) {
            val done = java.util.concurrent.CountDownLatch(1)
            var summary = JSONObject()
            slot.run.worker.post {
                summary = try {
                    slot.module.stop()
                    slot.module.result()
                } catch (e: Throwable) {
                    r.error("stop", e)
                    JSONObject()
                }
                done.countDown()
            }
            done.await(15, java.util.concurrent.TimeUnit.SECONDS)
            summaries.put(JSONObject().put("module", slot.name).put("summary", summary))
            if (slots.size != 1) {
                val keys = summary.keys()
                while (keys.hasNext()) {
                    val key = keys.next()
                    flat.put(slot.name + "." + key, summary.get(key))
                }
            }
            try {
                slot.files.closeAll()
            } catch (_: Exception) {
            }
            slot.run.workerThread.quitSafely()
        }
        val summary = if (slots.size == 1) summaries.optJSONObject(0)?.optJSONObject("summary") ?: JSONObject() else flat
        r.status = when (reason) {
            EndReason.DEADLINE, EndReason.DONE -> RunStatus.COMPLETED
            EndReason.ERROR -> RunStatus.FAILED
            else -> RunStatus.STOPPED
        }
        val end = Clock.elapsed()
        val result = JSONObject()
            .put("protocolVersion", Protocol.VERSION)
            .put("runId", r.runId)
            .put("module", r.moduleName)
            .put("status", r.status.wire)
            .put("reason", reason)
            .put("startedElapsedMs", r.startedElapsedMs)
            .put("endedEpochMs", System.currentTimeMillis())
            .put("endedElapsedMs", end)
            .put("durationMs", end - r.startedElapsedMs)
            .put("counters", Json.fromMap(r.counters))
            .put("lastError", r.lastError ?: JSONObject.NULL)
            .put("summary", summary)
            .put("modules", summaries)
        try {
            r.files.atomicWrite(Protocol.RESULT_FILE, result.toString(1))
            r.writeState()
        } catch (_: Exception) {
        }
        r.events.log("agent_end", r.status.wire)
        r.files.closeAll()
        slots.clear()
        run = null
        r.main.post {
            finishedListener?.invoke(r.runId)
            r.workerThread.quitSafely()
        }
        if (stopService) {
            r.main.post {
                if (run == null) {
                    releaseWakeLock()
                    stopForeground(STOP_FOREGROUND_REMOVE)
                    stopSelf()
                    // 收尾后结束进程：vivo 等系统会把空闲过的进程标记为可冻结，之后即使再开前台服务也会被冻结。
                    // 每次运行都从新进程开始，也不会残留上一次的内存加压等状态。
                    r.main.postDelayed({ if (run == null) android.os.Process.killProcess(android.os.Process.myPid()) }, EXIT_DELAY_MS)
                }
            }
        }
    }

    fun dispatch(runId: String?, cmd: String) {
        val r = run ?: return
        if (!runId.isNullOrEmpty() && runId != r.runId) {
            r.events.log("command_other_run", "$cmd run=$runId")
            return
        }
        r.events.log("command", cmd)
        when (cmd) {
            "stop" -> finish(EndReason.STOP_CMD)
            "abort" -> finish(EndReason.ABORT)
            else -> {
                val target = slots.firstOrNull { it.module.needsUi } ?: slots.firstOrNull()
                target?.run?.worker?.post {
                    try {
                        target.module.onCommand(cmd)
                    } catch (e: Exception) {
                        r.error("command", e)
                    }
                }
            }
        }
    }

    fun currentRunId(): String? = run?.runId

    fun currentModule(runId: String): AgentModule? {
        if (run?.runId != runId) return null
        return slots.firstOrNull { it.module.needsUi }?.module ?: slots.firstOrNull()?.module
    }

    override fun onDestroy() {
        if (run != null && !finishing) finishNow(EndReason.ERROR)
        releaseWakeLock()
        if (instance === this) instance = null
        super.onDestroy()
    }

    private fun goForeground(moduleName: String, lang: String, types: Int) {
        val ctx = L10n.wrap(this, lang)
        val notification = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_agent)
            .setContentTitle(ctx.getString(R.string.app_name))
            .setContentText(ctx.getString(R.string.notif_running, modulesLabel(ctx, moduleName)))
            .setOngoing(true)
            .build()
        try {
            if (Build.VERSION.SDK_INT >= 29) startForeground(NOTIF_ID, notification, types) else startForeground(NOTIF_ID, notification)
        } catch (e: Exception) {
            // 某个类型不被允许（例如没有相机权限或不在前台）：退回 specialUse，让心跳和日志照常进行，模块自己会报错。
            lastForegroundError = "${e.javaClass.simpleName}: ${e.message}"
            if (Build.VERSION.SDK_INT >= 29) {
                startForeground(NOTIF_ID, notification, ModuleTypes.fallback())
            } else {
                startForeground(NOTIF_ID, notification)
            }
        }
        foregroundRunning = true
    }

    private fun ensureChannel() {
        val nm = getSystemService(NotificationManager::class.java)
        if (nm.getNotificationChannel(CHANNEL) == null) {
            val ch = NotificationChannel(CHANNEL, L10n.wrap(this, L10n.saved(this)).getString(R.string.notif_channel), NotificationManager.IMPORTANCE_LOW)
            ch.setShowBadge(false)
            nm.createNotificationChannel(ch)
        }
    }

    private fun acquireWakeLock(deadline: Long) {
        releaseWakeLock()
        val pm = getSystemService(PowerManager::class.java)
        val remaining = if (deadline > 0) (deadline - Clock.elapsed()).coerceAtLeast(0) else MAX_RUN_MS
        val timeout = (remaining + WAKE_EXTRA_MS).coerceAtMost(MAX_RUN_MS + WAKE_EXTRA_MS)
        wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "TestEngineerAgent:run").apply {
            setReferenceCounted(false)
            acquire(timeout)
        }
    }

    private fun releaseWakeLock() {
        wakeLock?.let { if (it.isHeld) it.release() }
        wakeLock = null
    }

    companion object {
        const val ACTION_START = "com.testengineer.agent.START"
        const val EXTRA_PLAN_JSON = "plan_json"
        const val EXTRA_MODULES_JSON = "modules_json"
        const val EXTRA_MODULES_B64 = "modules_b64"
        private const val CHANNEL = "agent"
        private const val NOTIF_ID = 1
        private const val TICK_MS = 1000L
        private const val WAKE_EXTRA_MS = 5 * 60 * 1000L
        private const val MAX_RUN_MS = 72 * 3600 * 1000L
        private const val EXIT_DELAY_MS = 1500L

        @Volatile var instance: AgentService? = null
            private set

        /** 当前运行的 (runId, 模块名)，没有运行时为空；给桌面入口显示状态用。 */
        fun currentRun(): Pair<String, String>? = instance?.run?.let { it.runId to it.moduleName }

        @Volatile var foregroundRunning = false
        @Volatile var lastForegroundError: String? = null

        /** 模块启动后通知 GuideActivity（主线程）。 */
        var uiListener: ((String) -> Unit)? = null

        /** 运行结束后通知 GuideActivity（主线程）。 */
        var finishedListener: ((String) -> Unit)? = null

        fun runsRoot(ctx: Context): File {
            @Suppress("DEPRECATION")
            val media = ctx.externalMediaDirs.firstOrNull { it != null }
            return File(media ?: ctx.getExternalFilesDir(null) ?: ctx.filesDir, "runs")
        }

        fun modulesLabel(ctx: Context, names: String): String =
            names.split(',').map { it.trim() }.filter { it.isNotEmpty() }.joinToString("、") { moduleLabel(ctx, it) }

        fun moduleLabel(ctx: Context, name: String): String {
            val id = when (name) {
                "idle" -> R.string.module_idle
                "gpu" -> R.string.module_gpu
                "video" -> R.string.module_video
                "audio" -> R.string.module_audio
                "record" -> R.string.module_record
                "camcorder" -> R.string.module_camcorder
                "memory" -> R.string.module_memory
                "sensor" -> R.string.module_sensor
                "gnss" -> R.string.module_gnss
                "wifi" -> R.string.module_wifi
                "bt" -> R.string.module_bt
                "camera" -> R.string.module_camera
                else -> 0
            }
            return if (id != 0) ctx.getString(id) else name
        }
    }
}

/**
 * 各模块需要的前台服务类型。在服务真正创建模块之前就要决定，所以单独放在这里。
 * 只使用当前系统版本认识的类型：specialUse 是 34 起才有，camera / microphone 是 30 起才有。
 */
@SuppressLint("InlinedApi")
object ModuleTypes {
    fun combine(specs: List<ModuleSpec>): Int {
        if (specs.isEmpty()) return fallback()
        var types = 0
        for (spec in specs) types = types or of(spec.name, spec.plan)
        return if (types == 0) fallback() else types
    }

    fun of(name: String, plan: Plan): Int {
        val sdk = Build.VERSION.SDK_INT
        if (sdk < 29) return 0
        val special = if (sdk >= 34) ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE else 0
        val camera = if (sdk >= 30) ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA else 0
        val mic = if (sdk >= 30) ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE else 0
        return when (name) {
            "video", "audio" -> ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
            "record" -> mic or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
            "camcorder" -> camera or (if (plan.bool("audio", false)) mic else 0)
            "camera" -> camera
            "gnss" -> ServiceInfo.FOREGROUND_SERVICE_TYPE_LOCATION
            "wifi" -> ServiceInfo.FOREGROUND_SERVICE_TYPE_LOCATION or special
            "bt" -> ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
            else -> special
        }
    }

    /** 某个类型不被允许时的退路。 */
    fun fallback(): Int = of("idle", Plan.parse(null))
}

/**
 * 兜底：拍照和录像各自打开相机会互相挤掉。电脑端会把拍照并进录像模块（snapshot_interval_s，同一相机会话抓拍），
 * 录音和带声音的录像改成共享采集（record.shared + camcorder.audio_shared）。旧版电脑端没合并时，这里跳过后启动的那个。
 */
object ModuleConflicts {
    fun blockedBy(spec: ModuleSpec, started: Set<String>): String? = when (spec.name) {
        "camera" -> if ("camcorder" in started) "camcorder" else null
        "camcorder" -> if ("camera" in started) "camera" else null
        else -> null
    }
}
