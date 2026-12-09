package com.testengineer.agent.modules.memory

import android.app.ActivityManager
import android.content.ComponentCallbacks2
import android.content.res.Configuration
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLSurface
import android.opengl.GLES30
import android.os.Debug
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject
import java.nio.ByteBuffer

/**
 * 内存加压（APK 补充模式）。APK 是普通前台服务应用，oom_score_adj 和真实应用一样。
 * mode=app：逐步申请 Java 堆（largeHeap）和 direct 内存，记录 onTrimMemory 时间线；被系统回收后由运行器重启并记录，
 * 当前占用量每秒写在 agent-state.json 的 counters 里，所以被杀时最后的占用量也有据可查。
 * mode=gl：持续创建 GL 纹理（离屏 EGL），直到达到目标或者分配失败。
 * plan：target_mb，step_mb（16），step_interval_ms（1000），java_ratio（0.5，app 模式下 Java 堆所占比例），hold（达到目标后保持）。
 */
class MemoryModule(run: AgentRun) : AgentModule(run), ComponentCallbacks2 {
    private val mode = run.plan.str("mode", "app")
    private val am = run.context.getSystemService(ActivityManager::class.java)
    private val targetMb = run.plan.int("target_mb", if (mode == "gl") 1024 else am.largeMemoryClass * 2)
    private val stepMb = run.plan.int("step_mb", 16).coerceIn(1, 256)
    private val stepInterval = run.plan.long("step_interval_ms", 1000).coerceAtLeast(50)
    private val javaRatio = run.plan.double("java_ratio", 0.5).coerceIn(0.0, 1.0)

    private lateinit var load: CsvLog
    private val javaBlocks = ArrayList<ByteArray>()
    private val directBlocks = ArrayList<ByteBuffer>()
    @Volatile private var javaMb = 0
    @Volatile private var directMb = 0
    @Volatile private var glMb = 0
    private var javaFailedAtMb = -1
    private var directFailedAtMb = -1
    @Volatile private var glFailedAtMb = -1
    private val trims = ArrayList<JSONObject>()
    private var lastTrim = -1
    private var lastPssMb = -1
    private var lastPssAt = 0L
    @Volatile private var stopFlag = false
    private var glThread: Thread? = null

    private var allocThread: Thread? = null

    /** 分配放在单独线程：分配被系统阻塞时，工作线程上的心跳和截止时间检查不受影响。 */
    private fun allocLoop() {
        while (!stopFlag && javaMb + directMb < targetMb) {
            allocateStep()
            try {
                Thread.sleep(stepInterval)
            } catch (_: InterruptedException) {
                return
            }
        }
        if (!stopFlag && javaMb + directMb >= targetMb) run.events.log("memory_target_reached", "${javaMb + directMb}MB")
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "java_mb", "direct_mb", "gl_mb", "heap_used_mb", "heap_max_mb", "pss_mb", "last_trim", "avail_mb", "low_memory"))
        run.context.applicationContext.registerComponentCallbacks(this)
        run.events.log("memory_class", "memoryClass=${am.memoryClass} largeMemoryClass=${am.largeMemoryClass} maxHeapMb=${Runtime.getRuntime().maxMemory() shr 20}")
        run.status = RunStatus.RUNNING
        run.phase = mode
        if (mode == "gl") glThread = Thread({ glLoop() }, "memory-gl").apply { start() }
        else allocThread = Thread({ allocLoop() }, "memory-alloc").apply { start() }
    }

    private fun allocateStep() {
        // 按比例分配；某一种已经分配失败时，只用另一种。
        val wantJava = javaFailedAtMb < 0 && (directFailedAtMb >= 0 || (javaMb + directMb + stepMb) * javaRatio > javaMb)
        if (wantJava) {
            try {
                val b = ByteArray(stepMb shl 20)
                // 写每一页，让内存真正被占用。
                var i = 0
                while (i < b.size) { b[i] = 1; i += 4096 }
                javaBlocks += b
                javaMb += stepMb
            } catch (e: OutOfMemoryError) {
                javaFailedAtMb = javaMb
                run.events.log("memory_java_oom", "${javaMb}MB")
            }
        } else if (directFailedAtMb < 0) {
            try {
                val b = ByteBuffer.allocateDirect(stepMb shl 20)
                var i = 0
                while (i < b.capacity()) { b.put(i, 1); i += 4096 }
                directBlocks += b
                directMb += stepMb
            } catch (e: OutOfMemoryError) {
                directFailedAtMb = directMb
                run.events.log("memory_direct_oom", "${directMb}MB")
            }
        }
        if (javaFailedAtMb >= 0 && directFailedAtMb >= 0) {
            run.events.log("memory_alloc_exhausted", "${javaMb + directMb}MB")
            Thread.currentThread().interrupt()
        }
    }

    private fun glLoop() {
        val display = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val v = IntArray(2)
        EGL14.eglInitialize(display, v, 0, v, 1)
        val cfgs = arrayOfNulls<EGLConfig>(1)
        val n = IntArray(1)
        EGL14.eglChooseConfig(display, intArrayOf(EGL14.EGL_RENDERABLE_TYPE, 0x40, EGL14.EGL_SURFACE_TYPE, EGL14.EGL_PBUFFER_BIT, EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8, EGL14.EGL_NONE), 0, cfgs, 0, 1, n, 0)
        var ctx: EGLContext = EGL14.EGL_NO_CONTEXT
        var surf: EGLSurface = EGL14.EGL_NO_SURFACE
        val textures = ArrayList<Int>()
        try {
            ctx = EGL14.eglCreateContext(display, cfgs[0], EGL14.EGL_NO_CONTEXT, intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 3, EGL14.EGL_NONE), 0)
            surf = EGL14.eglCreatePbufferSurface(display, cfgs[0], intArrayOf(EGL14.EGL_WIDTH, 16, EGL14.EGL_HEIGHT, 16, EGL14.EGL_NONE), 0)
            EGL14.eglMakeCurrent(display, surf, surf, ctx)
            val fbo = IntArray(1)
            GLES30.glGenFramebuffers(1, fbo, 0)
            // 每张 2048×2048 RGBA = 16 MB，挂到 FBO 上清屏，保证驱动真正分配显存。
            val side = 2048
            val texMb = side * side * 4 shr 20
            while (!stopFlag && glMb + texMb <= targetMb) {
                val id = IntArray(1)
                GLES30.glGenTextures(1, id, 0)
                GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, id[0])
                GLES30.glTexStorage2D(GLES30.GL_TEXTURE_2D, 1, GLES30.GL_RGBA8, side, side)
                GLES30.glBindFramebuffer(GLES30.GL_FRAMEBUFFER, fbo[0])
                GLES30.glFramebufferTexture2D(GLES30.GL_FRAMEBUFFER, GLES30.GL_COLOR_ATTACHMENT0, GLES30.GL_TEXTURE_2D, id[0], 0)
                GLES30.glViewport(0, 0, side, side)
                GLES30.glClearColor(0.1f, 0.2f, 0.3f, 1f)
                GLES30.glClear(GLES30.GL_COLOR_BUFFER_BIT)
                GLES30.glFinish()
                val err = GLES30.glGetError()
                if (err != GLES30.GL_NO_ERROR) {
                    glFailedAtMb = glMb
                    run.events.log("memory_gl_alloc_failed", "${glMb}MB err=0x${Integer.toHexString(err)}")
                    GLES30.glDeleteTextures(1, id, 0)
                    break
                }
                textures += id[0]
                glMb += texMb
                Thread.sleep(stepInterval)
            }
            if (glFailedAtMb < 0 && !stopFlag) run.events.log("memory_target_reached", "gl ${glMb}MB")
            while (!stopFlag) Thread.sleep(200)
            GLES30.glDeleteTextures(textures.size, textures.toIntArray(), 0)
        } catch (e: Exception) {
            run.error("memory_gl", e)
        } finally {
            EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            if (surf != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(display, surf)
            if (ctx != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(display, ctx)
            EGL14.eglTerminate(display)
        }
    }

    override fun tick(nowElapsed: Long) {
        val rt = Runtime.getRuntime()
        val used = (rt.totalMemory() - rt.freeMemory()) shr 20
        // PSS 读取较慢，每 5 秒一次。
        if (nowElapsed - lastPssAt >= 5000) {
            lastPssAt = nowElapsed
            lastPssMb = (Debug.getPss() shr 10).toInt()
        }
        val mi = ActivityManager.MemoryInfo()
        am.getMemoryInfo(mi)
        load.row(listOf(nowElapsed, javaMb, directMb, glMb, used, rt.maxMemory() shr 20, lastPssMb, lastTrim, mi.availMem shr 20, mi.lowMemory))
        load.flush()
        run.setCounter("java_mb", javaMb)
        run.setCounter("direct_mb", directMb)
        run.setCounter("gl_mb", glMb)
        run.setCounter("pss_mb", lastPssMb)
        run.setCounter("last_trim", lastTrim)
    }

    override fun onTrimMemory(level: Int) {
        lastTrim = level
        val o = JSONObject().put("elapsedMs", Clock.elapsed()).put("level", level).put("javaMb", javaMb).put("directMb", directMb).put("glMb", glMb)
        synchronized(trims) { trims += o }
        run.count("trim_events")
        run.events.log("on_trim_memory", "level=$level java=$javaMb direct=$directMb gl=$glMb")
    }

    override fun onConfigurationChanged(newConfig: Configuration) {}

    @Deprecated("Deprecated in Java")
    override fun onLowMemory() {
        run.events.log("on_low_memory", "java=$javaMb direct=$directMb gl=$glMb")
    }

    override fun stop() {
        stopFlag = true
        allocThread?.interrupt()
        allocThread?.join(3000)
        glThread?.join(3000)
        run.context.applicationContext.unregisterComponentCallbacks(this)
        javaBlocks.clear()
        directBlocks.clear()
    }

    override fun result(): JSONObject = JSONObject()
        .put("mode", mode)
        .put("targetMb", targetMb)
        .put("memoryClassMb", am.memoryClass)
        .put("largeMemoryClassMb", am.largeMemoryClass)
        .put("javaMb", javaMb).put("directMb", directMb).put("glMb", glMb)
        .put("javaFailedAtMb", javaFailedAtMb).put("directFailedAtMb", directFailedAtMb).put("glFailedAtMb", glFailedAtMb)
        .put("trims", synchronized(trims) { JSONArray(trims) })
}
