package com.testengineer.agent.core

/** agent-events.log：每行 `elapsedMs\t类型\t详情`，只追加。 */
class EventLog(files: RunFiles) {
    private val out = files.appender(FILE)

    @Synchronized
    fun log(type: String, detail: String = "") {
        out.line(Clock.elapsed().toString() + "\t" + clean(type) + "\t" + clean(detail))
        out.flush()
    }

    companion object {
        const val FILE = "agent-events.log"
        private fun clean(s: String) = s.replace('\t', ' ').replace('\n', ' ').replace('\r', ' ')
    }
}
