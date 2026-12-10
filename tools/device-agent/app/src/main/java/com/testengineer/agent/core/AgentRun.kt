package com.testengineer.agent.core

import android.content.Context
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import com.testengineer.agent.BuildConfigInfo
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.ConcurrentHashMap

/**
 * 一次运行的共享状态：参数、数据目录、事件、计数器、状态文件。
 * 模块在自己的线程里更新计数器；状态文件由服务每秒写一次。
 */
class AgentRun(
    val context: Context,
    val runId: String,
    val moduleName: String,
    val plan: Plan,
    /** 截止时间（elapsedRealtime），0 表示没有截止时间（由模块自己结束或等停止命令）。 */
    val deadlineElapsedMs: Long,
    val lang: String,
    val files: RunFiles,
    sharedEvents: EventLog? = null,
) {
    val events = sharedEvents ?: EventLog(files)

    /** 按 lang 选择语言的 Context，只用来取界面文字。 */
    val localized: Context by lazy { L10n.wrap(context, lang) }

    fun str(resId: Int, vararg args: Any): String = localized.getString(resId, *args)
    val startedElapsedMs: Long = Clock.elapsed()
    val counters: MutableMap<String, Any> = ConcurrentHashMap()

    @Volatile var status: RunStatus = RunStatus.STARTING
    @Volatile var stepId: String? = null
    @Volatile var stepIndex: Int = -1
    @Volatile var stepCount: Int = 0
    @Volatile var stepTitle: String? = null
    @Volatile var stepStatus: String? = null
    @Volatile var stepRemainingMs: Long = -1
    @Volatile var phase: String? = null
    @Volatile var lastError: String? = null

    /** 模块的工作线程（传感器回调、相机回调、计算都在这里）。未捕获异常只停这条线程，不结束整个进程。 */
    val workerThread = HandlerThread("agent-$moduleName").apply {
        uncaughtExceptionHandler = Thread.UncaughtExceptionHandler { _, e ->
            try {
                error("thread", e)
            } catch (_: Exception) {
            }
        }
        start()
    }
    val worker = Handler(workerThread.looper)
    val main = Handler(Looper.getMainLooper())

    /** 由服务注入：模块调用它请求结束本次运行。 */
    @Volatile var finishRequest: ((String) -> Unit)? = null

    fun requestFinish(reason: String) {
        finishRequest?.invoke(reason)
    }

    fun count(key: String, delta: Long = 1) {
        counters.compute(key) { _, v -> ((v as? Number)?.toLong() ?: 0L) + delta }
    }

    fun setCounter(key: String, value: Any) {
        counters[key] = value
    }

    fun error(where: String, e: Throwable) {
        lastError = "$where: ${e.javaClass.simpleName}: ${e.message}"
        events.log("error", lastError ?: where)
    }

    fun remainingMs(): Long = if (deadlineElapsedMs <= 0) -1 else deadlineElapsedMs - Clock.elapsed()

    fun stateJson(): JSONObject {
        val o = JSONObject()
        o.put("protocolVersion", Protocol.VERSION)
        o.put("agentVersion", BuildConfigInfo.versionName(context))
        o.put("agentVersionCode", BuildConfigInfo.versionCode(context))
        o.put("runId", runId)
        o.put("module", moduleName)
        o.put("status", status.wire)
        o.put("phase", phase ?: JSONObject.NULL)
        o.put("stepId", stepId ?: JSONObject.NULL)
        o.put("stepIndex", stepIndex)
        o.put("stepCount", stepCount)
        o.put("stepTitle", stepTitle ?: JSONObject.NULL)
        o.put("stepStatus", stepStatus ?: JSONObject.NULL)
        o.put("stepRemainingMs", stepRemainingMs)
        o.put("startedElapsedMs", startedElapsedMs)
        o.put("deadlineElapsedMs", deadlineElapsedMs)
        o.put("heartbeatElapsedMs", Clock.elapsed())
        o.put("heartbeatUptimeMs", Clock.uptimeMs())
        o.put("heartbeatEpochMs", System.currentTimeMillis())
        o.put("counters", Json.fromMap(counters))
        o.put("lastError", lastError ?: JSONObject.NULL)
        return o
    }

    fun writeState() {
        files.atomicWrite(Protocol.STATE_FILE, stateJson().toString(1))
    }
}

object Json {
    fun fromMap(map: Map<String, Any?>): JSONObject {
        val o = JSONObject()
        for ((k, v) in map.toSortedMap()) o.put(k, wrap(v))
        return o
    }

    fun wrap(v: Any?): Any = when (v) {
        null -> JSONObject.NULL
        is Double -> if (v.isNaN() || v.isInfinite()) JSONObject.NULL else v
        is Float -> if (v.isNaN() || v.isInfinite()) JSONObject.NULL else v.toDouble()
        is Map<*, *> -> JSONObject().also { o -> v.forEach { (k, x) -> o.put(k.toString(), wrap(x)) } }
        is Iterable<*> -> JSONArray().also { a -> v.forEach { a.put(wrap(it)) } }
        is DoubleArray -> JSONArray().also { a -> v.forEach { a.put(wrap(it)) } }
        is LongArray -> JSONArray().also { a -> v.forEach { a.put(it) } }
        is IntArray -> JSONArray().also { a -> v.forEach { a.put(it) } }
        is JSONObject, is JSONArray, is Number, is Boolean, is String -> v
        else -> v.toString()
    }
}
