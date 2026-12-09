package com.testengineer.agent.core

/** 和电脑端约定的协议常量。改动不兼容时把 VERSION 加一，电脑端据此提示更新 APK。 */
object Protocol {
    const val VERSION = 1
    const val ACTION_CMD = "com.testengineer.agent.CMD"

    const val EXTRA_RUN_ID = "run_id"
    const val EXTRA_MODULE = "module"
    const val EXTRA_PLAN_B64 = "plan_b64"
    const val EXTRA_DEADLINE = "deadline_elapsed_ms"
    const val EXTRA_LANG = "lang"
    const val EXTRA_CMD = "cmd"

    const val STATE_FILE = "agent-state.json"
    const val RESULT_FILE = "agent-result.json"
    const val LOAD_FILE = "agent-load.csv"
    const val STEPS_FILE = "steps.json"
    const val STOP_FILE = "stop"

    /** 运行 ID 只允许这些字符，避免路径穿越。 */
    fun sanitizeRunId(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val s = raw.trim()
        if (s.length > 80 || !s.all { it.isLetterOrDigit() || it == '-' || it == '_' || it == '.' } || s.startsWith(".")) return null
        return s
    }
}

enum class RunStatus(val wire: String) {
    STARTING("starting"),
    RUNNING("running"),
    GUIDING("guiding"),
    FINISHING("finishing"),
    COMPLETED("completed"),
    STOPPED("stopped"),
    FAILED("failed"),
}

/** 结束原因，写进 agent-result.json 的 reason。 */
object EndReason {
    const val DEADLINE = "deadline"
    const val STOP_CMD = "stop_command"
    const val STOP_FILE = "stop_file"
    const val ABORT = "abort"
    const val DONE = "done"
    const val ERROR = "error"
    const val SUPERSEDED = "superseded"
}
