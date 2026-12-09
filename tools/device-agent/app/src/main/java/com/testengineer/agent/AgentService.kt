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
import com.testengineer.agent.core.Plan
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunFiles
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.modules.AgentModule
import org.json.JSONObject
import java.io.File

/**
 * 前台服务：模块生命周期、截止时间、心跳、stop 文件、wake lock。
 * 同一时间只跑一个运行；新的启动请求会先结束旧的运行。
 */
class AgentService : Service() {
    private var run: AgentRun? = null
    private var module: AgentModule? = null
    private var wakeLock: PowerManager.WakeLock? = null
    @Volatile private var finishing = false

    private val tickRunnable = object : Runnable {
        override fun run() {
            val r = run ?: return
            if (finishing) return
            val now = Clock.elapsed()
            try {
                module?.tick(now)
            } catch (e: Exception) {
                r.error("tick", e)
                r.count("tick_errors")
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
        val moduleName = intent.getStringExtra(Protocol.EXTRA_MODULE) ?: "idle"
        val plan = Plan.parse(intent.getStringExtra(EXTRA_PLAN_JSON))
        val deadline = intent.getLongExtra(Protocol.EXTRA_DEADLINE, 0L)
        val lang = L10n.normalize(intent.getStringExtra(Protocol.EXTRA_LANG) ?: L10n.saved(this))

        // 先进前台，startForegroundService 之后 5 秒内必须调用。
        val types = ModuleTypes.of(moduleName, plan)
        goForeground(moduleName, lang, types)

        val old = run
        if (old != null) {
            if (old.runId == runId && !finishing) {
                old.events.log("start_repeated", moduleName)
                return START_NOT_STICKY
            }
            finishNow(EndReason.SUPERSEDED)
        }
        startRun(runId, moduleName, plan, deadline, lang)
        return START_NOT_STICKY
    }

    private fun startRun(runId: String, moduleName: String, plan: Plan, deadline: Long, lang: String) {
        finishing = false
        val files = RunFiles(File(runsRoot(this), runId))
        files.delete(Protocol.STOP_FILE)
        files.delete(Protocol.RESULT_FILE)
        val r = AgentRun(this, runId, moduleName, plan, deadline, lang, files)
        run = r
        r.finishRequest = { reason -> finish(reason) }
        r.events.log("agent_start", "module=$moduleName protocol=${Protocol.VERSION} version=${BuildConfigInfo.versionName(this)} sdk=${Build.VERSION.SDK_INT}")
        r.events.log("clock", "elapsed=${Clock.elapsed()} uptime=${Clock.uptimeMs()}")
        r.events.log("plan", plan.toString())
        files.atomicWrite("plan.json", plan.json.toString(1))
        acquireWakeLock(deadline)
        r.writeState()

        r.worker.post {
            try {
                val m = ModuleRegistry.create(moduleName, r)
                module = m
                m.start()
                if (r.status == RunStatus.STARTING) r.status = RunStatus.RUNNING
                r.writeState()
                r.main.post { uiListener?.invoke(r.runId) }
                r.worker.postDelayed(tickRunnable, TICK_MS)
            } catch (e: Throwable) {
                r.error("start", e)
                finish(EndReason.ERROR)
            }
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
        val m = module
        val summary = try {
            m?.stop()
            m?.result() ?: JSONObject()
        } catch (e: Throwable) {
            r.error("stop", e)
            JSONObject()
        }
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
            .put("endedElapsedMs", end)
            .put("durationMs", end - r.startedElapsedMs)
            .put("counters", Json.fromMap(r.counters))
            .put("lastError", r.lastError ?: JSONObject.NULL)
            .put("summary", summary)
        try {
            r.files.atomicWrite(Protocol.RESULT_FILE, result.toString(1))
            r.writeState()
        } catch (_: Exception) {
        }
        r.events.log("agent_end", r.status.wire)
        r.files.closeAll()
        module = null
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
            else -> r.worker.post {
                try {
                    module?.onCommand(cmd)
                } catch (e: Exception) {
                    r.error("command", e)
                }
            }
        }
    }

    fun currentRunId(): String? = run?.runId

    fun currentModule(runId: String): AgentModule? = if (run?.runId == runId) module else null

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
            .setContentText(ctx.getString(R.string.notif_running, moduleLabel(ctx, moduleName)))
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
