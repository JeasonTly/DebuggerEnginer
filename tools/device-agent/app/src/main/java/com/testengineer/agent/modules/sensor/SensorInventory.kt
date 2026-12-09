package com.testengineer.agent.modules.sensor

import android.hardware.Sensor
import android.hardware.SensorManager
import org.json.JSONArray
import org.json.JSONObject

/** 传感器清单，写入 sensors/inventory.json，供报告使用。 */
object SensorInventory {
    fun json(sm: SensorManager): JSONArray {
        val arr = JSONArray()
        for (s in sm.getSensorList(Sensor.TYPE_ALL)) {
            arr.put(
                JSONObject()
                    .put("key", key(s))
                    .put("type", s.type)
                    .put("stringType", s.stringType ?: "")
                    .put("name", s.name ?: "")
                    .put("vendor", s.vendor ?: "")
                    .put("version", s.version)
                    .put("maximumRange", s.maximumRange.toDouble())
                    .put("resolution", s.resolution.toDouble())
                    .put("powerMa", s.power.toDouble())
                    .put("minDelayUs", s.minDelay)
                    .put("maxDelayUs", s.maxDelay)
                    .put("reportingMode", reportingMode(s.reportingMode))
                    .put("wakeUp", s.isWakeUpSensor)
                    .put("fifoMaxEvents", s.fifoMaxEventCount)
                    .put("dynamic", s.isDynamicSensor),
            )
        }
        return arr
    }

    /** 文件名用的标识：类型名（去掉 android.sensor. 前缀）加序号，避免同类型多个传感器重名。 */
    fun key(s: Sensor): String {
        val raw = s.stringType?.takeIf { it.isNotBlank() } ?: "type${s.type}"
        val t = raw.removePrefix("android.sensor.").replace(Regex("[^A-Za-z0-9_]"), "_").trim('_').ifEmpty { "type${s.type}" }
        return t + (if (s.isWakeUpSensor) "_wakeup" else "") + "_" + Integer.toHexString((s.name + s.vendor).hashCode() and 0xffff)
    }

    fun reportingMode(m: Int): String = when (m) {
        Sensor.REPORTING_MODE_CONTINUOUS -> "continuous"
        Sensor.REPORTING_MODE_ON_CHANGE -> "on_change"
        Sensor.REPORTING_MODE_ONE_SHOT -> "one_shot"
        Sensor.REPORTING_MODE_SPECIAL_TRIGGER -> "special"
        else -> m.toString()
    }
}
