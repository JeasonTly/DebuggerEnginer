package com.testengineer.agent.core

import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject

/** 测试参数：电脑端以 JSON 的 Base64 传入（`--es plan_b64`）。缺省值由各模块决定。 */
class Plan(val json: JSONObject) {
    fun str(key: String, def: String): String = if (json.has(key) && !json.isNull(key)) json.optString(key, def) else def
    fun int(key: String, def: Int): Int = if (json.has(key)) json.optInt(key, def) else def
    fun long(key: String, def: Long): Long = if (json.has(key)) json.optLong(key, def) else def
    fun double(key: String, def: Double): Double = if (json.has(key)) json.optDouble(key, def) else def
    fun bool(key: String, def: Boolean): Boolean = if (json.has(key)) json.optBoolean(key, def) else def
    fun has(key: String): Boolean = json.has(key) && !json.isNull(key)

    fun strList(key: String, def: List<String> = emptyList()): List<String> {
        val v = json.opt(key) ?: return def
        return when (v) {
            is JSONArray -> (0 until v.length()).map { v.optString(it) }.filter { it.isNotEmpty() }
            is String -> v.split(',').map { it.trim() }.filter { it.isNotEmpty() }
            else -> def
        }
    }

    fun intList(key: String, def: List<Int> = emptyList()): List<Int> = strList(key).mapNotNull { it.toIntOrNull() }.ifEmpty { def }

    fun obj(key: String): Plan = Plan(json.optJSONObject(key) ?: JSONObject())

    override fun toString(): String = json.toString()

    companion object {
        fun parse(text: String?): Plan = try {
            Plan(if (text.isNullOrBlank()) JSONObject() else JSONObject(text))
        } catch (_: Exception) {
            Plan(JSONObject())
        }

        fun fromBase64(b64: String?): Plan {
            if (b64.isNullOrBlank()) return Plan(JSONObject())
            return try {
                parse(String(Base64.decode(b64, Base64.DEFAULT), Charsets.UTF_8))
            } catch (_: IllegalArgumentException) {
                Plan(JSONObject())
            }
        }
    }
}
