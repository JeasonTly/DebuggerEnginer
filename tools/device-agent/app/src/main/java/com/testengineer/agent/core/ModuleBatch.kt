package com.testengineer.agent.core

import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject

/** 一次运行里要同时启动的手机端模块。 */
data class ModuleSpec(val name: String, val plan: Plan)

object ModuleBatch {
    fun fromJson(text: String?): List<ModuleSpec> {
        if (text.isNullOrBlank()) return emptyList()
        return try {
            val arr = JSONArray(text)
            buildList {
                for (i in 0 until arr.length()) {
                    val item = arr.optJSONObject(i) ?: continue
                    val name = item.optString("module").trim().lowercase()
                    if (name.isEmpty()) continue
                    add(ModuleSpec(name, Plan(item.optJSONObject("plan") ?: JSONObject())))
                }
            }
        } catch (_: Exception) {
            emptyList()
        }
    }

    fun fromBase64(b64: String?): List<ModuleSpec> {
        if (b64.isNullOrBlank()) return emptyList()
        return try {
            fromJson(String(Base64.decode(b64, Base64.DEFAULT), Charsets.UTF_8))
        } catch (_: Exception) {
            emptyList()
        }
    }

    fun toJson(specs: List<ModuleSpec>): String {
        val arr = JSONArray()
        for (spec in specs) {
            arr.put(JSONObject().put("module", spec.name).put("plan", spec.plan.json))
        }
        return arr.toString()
    }
}
