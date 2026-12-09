package com.testengineer.agent.modules

import com.testengineer.agent.GuideHost
import com.testengineer.agent.core.AgentRun
import org.json.JSONObject

/**
 * 模块的生命周期（除 UI 回调外都在 run.worker 线程上调用）：
 * start → 每秒 tick → stop → result。
 */
abstract class AgentModule(val run: AgentRun) {
    /** 是否需要 GuideActivity 留在前台（屏上渲染、相机预览、引导步骤）。 */
    open val needsUi: Boolean = false

    abstract fun start()

    /** 每秒调用一次，写 agent-load.csv 一行。 */
    open fun tick(nowElapsed: Long) {}

    abstract fun stop()

    /** 收尾时写进 agent-result.json 的 summary。 */
    open fun result(): JSONObject = JSONObject()

    /** 运行中的命令：next / skip / redo（stop、abort 由服务处理）。 */
    open fun onCommand(cmd: String) {
        run.events.log("command_ignored", cmd)
    }

    /** UI 回调在主线程上调用。 */
    open fun attachUi(host: GuideHost) {}

    open fun detachUi() {}
}
