package com.testengineer.agent

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import com.testengineer.agent.core.L10n
import com.testengineer.agent.core.ModuleBatch
import com.testengineer.agent.core.ModuleSpec
import com.testengineer.agent.core.Plan
import com.testengineer.agent.core.Protocol

/**
 * 统一入口：`am start -n com.testengineer.agent/.LaunchActivity --es run_id … --es module … --es plan_b64 … --el deadline_elapsed_ms … --es lang zh`
 * 从 Activity 启动前台服务，应用此时处于前台，Android 14 起的相机、麦克风类型前台服务才允许启动。
 */
@SuppressLint("CustomSplashScreen") // 不是启动页，只是 adb 的入口，立即关闭
class LaunchActivity : Activity() {
    private val handler = Handler(Looper.getMainLooper())

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val src = intent
        val runId = Protocol.sanitizeRunId(src.getStringExtra(Protocol.EXTRA_RUN_ID)) ?: ("manual-" + System.currentTimeMillis())
        val module = src.getStringExtra(Protocol.EXTRA_MODULE)?.trim()?.lowercase() ?: "idle"
        val plan = Plan.fromBase64(src.getStringExtra(Protocol.EXTRA_PLAN_B64))
        val specs = ModuleBatch.fromBase64(src.getStringExtra(AgentService.EXTRA_MODULES_B64)).ifEmpty {
            listOf(ModuleSpec(module, plan))
        }
        val lang = L10n.normalize(src.getStringExtra(Protocol.EXTRA_LANG) ?: L10n.saved(this))
        L10n.save(this, lang)
        val deadline = readDeadline(src)

        val svc = Intent(this, AgentService::class.java)
            .setAction(AgentService.ACTION_START)
            .putExtra(Protocol.EXTRA_RUN_ID, runId)
            .putExtra(Protocol.EXTRA_MODULE, specs.joinToString(",") { it.name })
            .putExtra(AgentService.EXTRA_PLAN_JSON, specs.first().plan.toString())
            .putExtra(AgentService.EXTRA_MODULES_JSON, ModuleBatch.toJson(specs))
            .putExtra(Protocol.EXTRA_DEADLINE, deadline)
            .putExtra(Protocol.EXTRA_LANG, lang)
        startForegroundService(svc)

        if (specs.any { ModuleRegistry.needsUi(it.name, it.plan) }) {
            startActivity(Intent(this, GuideActivity::class.java).putExtra(Protocol.EXTRA_RUN_ID, runId).putExtra(Protocol.EXTRA_LANG, lang))
            finish()
            return
        }
        // 等服务进入前台再关闭，保证前台服务启动时应用还在前台。
        val start = System.currentTimeMillis()
        handler.post(object : Runnable {
            override fun run() {
                if (AgentService.instance?.currentRunId() == runId || System.currentTimeMillis() - start > 3000) {
                    finish()
                } else {
                    handler.postDelayed(this, 50)
                }
            }
        })
    }

    /** deadline 可以是 long（--el）也可以是字符串（--es），兼容两种写法。 */
    private fun readDeadline(src: Intent): Long {
        val asLong = src.getLongExtra(Protocol.EXTRA_DEADLINE, Long.MIN_VALUE)
        if (asLong != Long.MIN_VALUE) return asLong
        val asInt = src.getIntExtra(Protocol.EXTRA_DEADLINE, Int.MIN_VALUE)
        if (asInt != Int.MIN_VALUE) return asInt.toLong()
        return src.getStringExtra(Protocol.EXTRA_DEADLINE)?.toLongOrNull() ?: 0L
    }
}
