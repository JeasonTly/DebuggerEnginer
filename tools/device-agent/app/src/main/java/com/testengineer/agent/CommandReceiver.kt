package com.testengineer.agent

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.testengineer.agent.core.Protocol

/** `am broadcast -n com.testengineer.agent/.CommandReceiver -a com.testengineer.agent.CMD --es run_id <id> --es cmd <cmd>` */
class CommandReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Protocol.ACTION_CMD) return
        val cmd = intent.getStringExtra(Protocol.EXTRA_CMD)?.trim()?.lowercase() ?: return
        if (cmd !in COMMANDS) return
        val runId = intent.getStringExtra(Protocol.EXTRA_RUN_ID)
        AgentService.instance?.dispatch(runId, cmd)
        resultCode = if (AgentService.instance?.currentRunId() != null) 1 else 0
    }

    companion object {
        val COMMANDS = setOf("stop", "next", "skip", "redo", "abort")
    }
}
