package com.testengineer.agent

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.widget.FrameLayout
import com.testengineer.agent.core.L10n
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.guide.GuidePanel
import com.testengineer.agent.modules.AgentModule

/** 界面能力，提供给需要界面的模块。全部在主线程上使用。 */
interface GuideHost {
    val activity: Activity
    /** 全屏内容区（GL 渲染、相机预览、视频画面），在引导面板下面。 */
    val content: FrameLayout
    val panel: GuidePanel
}

/**
 * 全屏引导界面：引导步骤、GPU 屏上渲染、相机预览、视频画面。
 * 只是模块的"窗口"，关闭它不会结束测试；测试结束时它自己关闭。
 */
class GuideActivity : Activity(), GuideHost {
    override val activity: Activity get() = this
    override lateinit var content: FrameLayout
    override lateinit var panel: GuidePanel

    private var runId: String? = null
    private var attached: AgentModule? = null
    private var attachTries = 0

    private val retryAttach = object : Runnable {
        override fun run() {
            if (!tryAttach() && attachTries++ < 100) content.postDelayed(this, 100)
            else if (attached == null) finish()
        }
    }

    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(L10n.wrap(newBase, L10n.saved(newBase)))
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        if (Build.VERSION.SDK_INT >= 27) {
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        } else {
            @Suppress("DEPRECATION")
            window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
        }
        val root = FrameLayout(this)
        root.setBackgroundColor(getColor(R.color.guide_bg))
        content = FrameLayout(this)
        panel = GuidePanel(this)
        root.addView(content, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        root.addView(panel, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        setContentView(root)
        hideSystemBars(root)
        if (Build.VERSION.SDK_INT >= 33) {
            // 返回键不关闭引导界面，避免误触打断测试。
            onBackInvokedDispatcher.registerOnBackInvokedCallback(android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT) {}
        }
        AgentService.uiListener = { id -> if (id == runId && attached == null) tryAttach() }
        AgentService.finishedListener = { id -> if (id == runId) finish() }
        bind(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        bind(intent)
    }

    private fun bind(src: Intent) {
        val id = Protocol.sanitizeRunId(src.getStringExtra(Protocol.EXTRA_RUN_ID)) ?: return
        if (id == runId && attached != null) return
        detach()
        runId = id
        panel.reset()
        panel.setTitle(getString(R.string.guide_waiting))
        attachTries = 0
        content.removeCallbacks(retryAttach)
        content.post(retryAttach)
    }

    private fun tryAttach(): Boolean {
        val id = runId ?: return false
        val m = AgentService.instance?.currentModule(id) ?: return false
        if (attached === m) return true
        detach()
        attached = m
        try {
            m.attachUi(this)
        } catch (e: Exception) {
            panel.setStatus(e.toString())
        }
        return true
    }

    private fun detach() {
        val m = attached ?: return
        attached = null
        try {
            m.detachUi()
        } catch (_: Exception) {
        }
        content.removeAllViews()
    }

    override fun onDestroy() {
        content.removeCallbacks(retryAttach)
        detach()
        panel.release()
        AgentService.uiListener = null
        AgentService.finishedListener = null
        super.onDestroy()
    }

    private fun hideSystemBars(root: View) {
        if (Build.VERSION.SDK_INT >= 30) {
            root.post {
                window.insetsController?.let {
                    it.hide(WindowInsets.Type.systemBars())
                    it.systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                }
            }
        } else {
            @Suppress("DEPRECATION")
            root.systemUiVisibility = View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
        }
    }
}
