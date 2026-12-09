package com.testengineer.agent.modules.gpu

import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLSurface
import android.opengl.GLES30
import android.opengl.GLSurfaceView
import android.util.DisplayMetrics
import android.view.WindowManager
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.guide.GuidePanel
import com.testengineer.agent.modules.AgentModule
import org.json.JSONObject
import javax.microedition.khronos.opengles.GL10

/**
 * GPU 压力（OpenGL ES 3.0）。
 * 屏上（默认）：GLSurfaceView 全屏渲染，尝试 eglSwapInterval(0) 关闭垂直同步限制。
 * 离屏：EGL pbuffer，每帧 glFinish。
 * plan：level=low|medium|high|custom，loops、layers（custom），offscreen，scale（渲染分辨率比例）。
 */
class GpuModule(run: AgentRun) : AgentModule(run) {
    private val offscreen = run.plan.bool("offscreen", false)
    private val scale = run.plan.double("scale", 1.0).coerceIn(0.1, 1.0)
    private val loops: Int
    private val layers: Int

    init {
        val lv = GpuScene.level(run.plan.str("level", "medium"))
        loops = run.plan.int("loops", lv.first).coerceIn(1, 4096)
        layers = run.plan.int("layers", lv.second).coerceIn(1, 64)
    }

    override val needsUi: Boolean get() = !offscreen

    private val stats = FrameStats()
    private lateinit var csv: CsvLog
    private val fpsHistory = ArrayList<Double>()
    @Volatile private var scene: GpuScene? = null
    @Volatile private var glInfo = JSONObject()
    @Volatile private var swapInterval0: Boolean? = null
    @Volatile private var visible = false
    @Volatile private var stopFlag = false
    private var offThread: Thread? = null
    private var view: GLSurfaceView? = null
    private var host: GuideHost? = null
    private var workTotal = 0.0

    override fun start() {
        csv = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "fps", "work_g", "ft_p50_ms", "ft_p95_ms", "ft_p99_ms", "frames_total", "rendering", "width", "height"))
        run.status = RunStatus.RUNNING
        run.phase = if (offscreen) "offscreen" else "onscreen"
        if (offscreen) {
            offThread = Thread({ offscreenLoop() }, "gpu-offscreen").apply { start() }
        } else {
            run.events.log("gpu_wait_ui", "")
        }
    }

    override fun tick(nowElapsed: Long) {
        val snap = stats.take()
        val sc = scene
        val fps = snap.frames.toDouble()
        val work = if (sc != null) fps * sc.workPerFrameG() else 0.0
        workTotal += work
        val rendering = offscreen || visible
        if (rendering && sc != null) fpsHistory.add(fps)
        csv.row(
            listOf(
                nowElapsed, fps, work,
                Stats.percentile(snap.intervalsMs, 0.5), Stats.percentile(snap.intervalsMs, 0.95), Stats.percentile(snap.intervalsMs, 0.99),
                snap.total, rendering, sc?.width ?: 0, sc?.height ?: 0,
            ),
        )
        csv.flush()
        run.setCounter("fps", fps)
        run.setCounter("frames_total", snap.total)
        run.setCounter("rendering", rendering)
        val h = host
        if (h != null) run.main.post { if (host === h) h.panel.setStatus(run.str(R.string.gpu_status, fps.toInt(), loops, layers)) }
    }

    override fun stop() {
        stopFlag = true
        offThread?.join(3000)
        run.main.post { detachUi() }
    }

    override fun attachUi(host: GuideHost) {
        if (offscreen) return
        this.host = host
        host.panel.reset()
        host.panel.setMode(GuidePanel.Mode.OVERLAY)
        host.panel.setStatus(run.str(R.string.gpu_starting))
        val v = GLSurfaceView(host.activity)
        v.setEGLContextClientVersion(3)
        v.preserveEGLContextOnPause = false
        v.setRenderer(object : GLSurfaceView.Renderer {
            override fun onSurfaceCreated(gl: GL10?, config: javax.microedition.khronos.egl.EGLConfig?) {
                val sc = GpuScene(loops, layers)
                try {
                    sc.init()
                } catch (e: Exception) {
                    run.error("gpu_init", e)
                    return
                }
                val ok = EGL14.eglSwapInterval(EGL14.eglGetCurrentDisplay(), 0)
                if (swapInterval0 == null) run.events.log("gpu_swap_interval0", ok.toString())
                swapInterval0 = ok
                captureGlInfo()
                scene = sc
                stats.resetClock()
            }

            override fun onSurfaceChanged(gl: GL10?, width: Int, height: Int) {
                scene?.resize(width, height)
                run.events.log("gpu_surface", "${width}x$height")
            }

            override fun onDrawFrame(gl: GL10?) {
                if (stopFlag) return
                val sc = scene ?: return
                sc.draw()
                stats.frame(System.nanoTime())
            }
        })
        v.renderMode = GLSurfaceView.RENDERMODE_CONTINUOUSLY
        host.content.addView(v)
        if (scale < 1.0) {
            v.post {
                val w = (v.width * scale).toInt().coerceAtLeast(16)
                val hh = (v.height * scale).toInt().coerceAtLeast(16)
                v.holder.setFixedSize(w, hh)
            }
        }
        view = v
        visible = true
        run.events.log("gpu_render_start", "onscreen")
    }

    override fun detachUi() {
        if (view != null) {
            run.events.log("gpu_render_paused", "ui_detached")
        }
        visible = false
        view?.onPause()
        view = null
        host = null
    }

    override fun result(): JSONObject = JSONObject()
        .put("mode", if (offscreen) "offscreen" else "onscreen")
        .put("loops", loops)
        .put("layers", layers)
        .put("scale", scale)
        .put("swapInterval0", swapInterval0 ?: JSONObject.NULL)
        .put("gl", glInfo)
        .put("framesTotal", stats.framesTotal)
        .put("workTotalG", workTotal)
        .put("fpsSeconds", fpsHistory.size)
        .put("fpsMean", Stats.mean(fpsHistory).let { if (it.isNaN()) JSONObject.NULL else it })
        .put("fpsFirst60Mean", Stats.mean(fpsHistory.take(60)).let { if (it.isNaN()) JSONObject.NULL else it })
        .put("fpsLast60Mean", Stats.mean(fpsHistory.takeLast(60)).let { if (it.isNaN()) JSONObject.NULL else it })
        .put("width", scene?.width ?: 0)
        .put("height", scene?.height ?: 0)

    private fun captureGlInfo() {
        glInfo = JSONObject()
            .put("renderer", GLES30.glGetString(GLES30.GL_RENDERER) ?: "")
            .put("vendor", GLES30.glGetString(GLES30.GL_VENDOR) ?: "")
            .put("version", GLES30.glGetString(GLES30.GL_VERSION) ?: "")
        run.events.log("gl_info", glInfo.toString())
    }

    private fun offscreenLoop() {
        val dm = DisplayMetrics()
        @Suppress("DEPRECATION")
        run.context.getSystemService(WindowManager::class.java).defaultDisplay.getRealMetrics(dm)
        val w = run.plan.int("width", (dm.widthPixels * scale).toInt()).coerceAtLeast(16)
        val h = run.plan.int("height", (dm.heightPixels * scale).toInt()).coerceAtLeast(16)
        val display: EGLDisplay = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val ver = IntArray(2)
        EGL14.eglInitialize(display, ver, 0, ver, 1)
        val attribs = intArrayOf(
            EGL14.EGL_RENDERABLE_TYPE, 0x40 /* EGL_OPENGL_ES3_BIT_KHR */, EGL14.EGL_SURFACE_TYPE, EGL14.EGL_PBUFFER_BIT,
            EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8, EGL14.EGL_NONE,
        )
        val configs = arrayOfNulls<EGLConfig>(1)
        val num = IntArray(1)
        var ctx: EGLContext = EGL14.EGL_NO_CONTEXT
        var surf: EGLSurface = EGL14.EGL_NO_SURFACE
        try {
            if (!EGL14.eglChooseConfig(display, attribs, 0, configs, 0, 1, num, 0) || num[0] == 0) throw IllegalStateException("no EGL config")
            ctx = EGL14.eglCreateContext(display, configs[0], EGL14.EGL_NO_CONTEXT, intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 3, EGL14.EGL_NONE), 0)
            surf = EGL14.eglCreatePbufferSurface(display, configs[0], intArrayOf(EGL14.EGL_WIDTH, w, EGL14.EGL_HEIGHT, h, EGL14.EGL_NONE), 0)
            if (!EGL14.eglMakeCurrent(display, surf, surf, ctx)) throw IllegalStateException("eglMakeCurrent failed")
            val sc = GpuScene(loops, layers)
            sc.init()
            sc.resize(w, h)
            captureGlInfo()
            scene = sc
            run.events.log("gpu_render_start", "offscreen ${w}x$h")
            while (!stopFlag) {
                sc.draw()
                GLES30.glFinish()
                stats.frame(System.nanoTime())
            }
        } catch (e: Exception) {
            run.error("gpu_offscreen", e)
        } finally {
            EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            if (surf != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(display, surf)
            if (ctx != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(display, ctx)
            EGL14.eglTerminate(display)
        }
    }
}
