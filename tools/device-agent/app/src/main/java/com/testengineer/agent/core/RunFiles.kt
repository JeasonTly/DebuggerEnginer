package com.testengineer.agent.core

import java.io.BufferedWriter
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStreamWriter
import java.nio.charset.StandardCharsets

/**
 * 一次测试的数据目录：原子覆盖写、只追加写、只保留最近 N 个大文件。
 * 所有文件都是 UTF-8、LF 换行，电脑端按偏移量增量拉取。
 */
class RunFiles(val dir: File, private val loadName: String = Protocol.LOAD_FILE) {
    private val appenders = HashMap<String, Appender>()

    private fun mapped(rel: String) = if (rel == Protocol.LOAD_FILE) loadName else rel

    init {
        dir.mkdirs()
    }

    fun file(rel: String): File = File(dir, mapped(rel)).also { it.parentFile?.mkdirs() }

    /** 先写 .tmp 再改名，电脑端任何时候读到的都是完整文件。 */
    fun atomicWrite(rel: String, text: String) {
        val target = file(rel)
        val tmp = File(target.parentFile, target.name + ".tmp")
        FileOutputStream(tmp).use { out ->
            out.write(text.toByteArray(StandardCharsets.UTF_8))
            out.fd.sync()
        }
        if (!tmp.renameTo(target)) {
            target.delete()
            tmp.renameTo(target)
        }
    }

    /** 取得一个长期打开的追加写入器，调用方按需 flush。 */
    @Synchronized
    fun appender(rel: String): Appender = appenders.getOrPut(mapped(rel)) { Appender(file(rel)) }

    @Synchronized
    fun flushAll() {
        appenders.values.forEach { it.flush() }
    }

    @Synchronized
    fun closeAll() {
        appenders.values.forEach { it.close() }
        appenders.clear()
    }

    /** 目录 [rel] 下以 [prefix] 开头的文件只保留最新的 [keep] 个（按文件名排序，文件名里带递增序号）。 */
    fun keepLatest(rel: String, prefix: String, keep: Int) {
        val d = File(dir, rel)
        val files = d.listFiles { f -> f.isFile && f.name.startsWith(prefix) && !f.name.endsWith(".tmp") } ?: return
        if (files.size <= keep) return
        files.sortedBy { it.name }.take(files.size - keep).forEach { it.delete() }
    }

    fun exists(rel: String): Boolean = File(dir, mapped(rel)).exists()

    fun delete(rel: String) {
        File(dir, mapped(rel)).delete()
    }

    class Appender(private val file: File) {
        private var writer: BufferedWriter? = null
        val isNew: Boolean = !file.exists() || file.length() == 0L

        @Synchronized
        fun line(text: String) {
            val w = writer ?: BufferedWriter(
                OutputStreamWriter(FileOutputStream(file, true), StandardCharsets.UTF_8),
                16 * 1024,
            ).also { writer = it }
            w.write(text)
            w.write("\n")
        }

        @Synchronized
        fun flush() {
            writer?.flush()
        }

        @Synchronized
        fun close() {
            writer?.flush()
            writer?.close()
            writer = null
        }
    }
}

/** 第一行写列名的 CSV，只追加。 */
class CsvLog(files: RunFiles, rel: String, columns: List<String>) {
    private val out = files.appender(rel)
    private val width = columns.size

    init {
        if (out.isNew) out.line(columns.joinToString(","))
    }

    fun row(values: List<Any?>) {
        require(values.size == width) { "CSV column count mismatch: ${values.size} != $width" }
        out.line(values.joinToString(",") { format(it) })
    }

    fun flush() = out.flush()

    companion object {
        fun format(v: Any?): String = when (v) {
            null -> ""
            is Double -> if (v.isNaN() || v.isInfinite()) "" else Fmt.num(v)
            is Float -> if (v.isNaN() || v.isInfinite()) "" else Fmt.num(v.toDouble())
            is Boolean -> if (v) "1" else "0"
            is String -> if (v.any { it == ',' || it == '"' || it == '\n' }) "\"" + v.replace("\"", "\"\"").replace("\n", " ") + "\"" else v
            else -> v.toString()
        }
    }
}

object Fmt {
    /** 固定小数位、不带千分位，和区域设置无关。 */
    fun num(v: Double, digits: Int = 3): String {
        if (v.isNaN() || v.isInfinite()) return ""
        val s = java.math.BigDecimal(v).setScale(digits, java.math.RoundingMode.HALF_UP).stripTrailingZeros().toPlainString()
        return if (s == "-0") "0" else s
    }
}
