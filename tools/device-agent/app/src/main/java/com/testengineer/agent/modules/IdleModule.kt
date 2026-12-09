package com.testengineer.agent.modules

import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import org.json.JSONObject

/** 空模块：只写心跳，用来验证启动、拔线续跑、重启和停止。 */
class IdleModule(run: AgentRun) : AgentModule(run) {
    private lateinit var csv: CsvLog
    private var ticks = 0L

    override fun start() {
        csv = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "uptime_ms", "tick"))
        run.status = com.testengineer.agent.core.RunStatus.RUNNING
    }

    override fun tick(nowElapsed: Long) {
        ticks++
        csv.row(listOf(nowElapsed, Clock.uptimeMs(), ticks))
        csv.flush()
        run.setCounter("ticks", ticks)
    }

    override fun stop() {}

    override fun result(): JSONObject = JSONObject().put("ticks", ticks)
}
