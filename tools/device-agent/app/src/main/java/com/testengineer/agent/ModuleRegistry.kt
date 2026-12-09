package com.testengineer.agent

import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.modules.AgentModule
import com.testengineer.agent.modules.IdleModule
import com.testengineer.agent.modules.bt.BtModule
import com.testengineer.agent.modules.camera.CameraModule
import com.testengineer.agent.modules.gnss.GnssModule
import com.testengineer.agent.modules.gpu.GpuModule
import com.testengineer.agent.modules.media.AudioModule
import com.testengineer.agent.modules.media.VideoModule
import com.testengineer.agent.modules.memory.MemoryModule
import com.testengineer.agent.modules.record.CamcorderModule
import com.testengineer.agent.modules.record.RecordModule
import com.testengineer.agent.modules.sensor.SensorModule
import com.testengineer.agent.modules.wifi.WifiModule

/** 模块名（`--es module`）到实现的映射。 */
object ModuleRegistry {
    val names = listOf("idle", "gpu", "video", "audio", "record", "camcorder", "memory", "sensor", "gnss", "wifi", "bt", "camera")

    fun create(name: String, run: AgentRun): AgentModule = when (name) {
        "idle" -> IdleModule(run)
        "gpu" -> GpuModule(run)
        "video" -> VideoModule(run)
        "audio" -> AudioModule(run)
        "record" -> RecordModule(run)
        "camcorder" -> CamcorderModule(run)
        "memory" -> MemoryModule(run)
        "sensor" -> SensorModule(run)
        "gnss" -> GnssModule(run)
        "wifi" -> WifiModule(run)
        "bt" -> BtModule(run)
        "camera" -> CameraModule(run)
        else -> throw IllegalArgumentException("unknown module: $name")
    }

    /**
     * 启动前就要知道是否需要界面，LaunchActivity 据此决定是否打开 GuideActivity。
     * 和各模块的 needsUi 保持一致。
     */
    fun needsUi(name: String, plan: com.testengineer.agent.core.Plan): Boolean = when (name) {
        "gpu" -> !plan.bool("offscreen", false)
        "video" -> true
        "record" -> plan.str("mode", "long") == "loopback"
        "sensor" -> plan.str("mode", "guided") == "guided"
        "gnss" -> plan.strList("phases", listOf("prepare", "ttff", "static")).contains("prepare")
        "camera" -> plan.strList("phases", listOf("place", "burst")).contains("place")
        else -> false
    }
}
