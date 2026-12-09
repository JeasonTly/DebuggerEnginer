package com.testengineer.agent.modules.gpu

import android.opengl.GLES30
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.util.Random

/**
 * 固定工作量的 GPU 负载：每层是一个全屏四边形，片段着色器做固定次数的浮点运算加纹理采样，
 * 多层叠加（开混合）制造 overdraw。每帧工作量 = loops × layers × 像素数，保证帧与帧可比。
 */
class GpuScene(val loops: Int, val layers: Int) {
    private var program = 0
    private var vbo = 0
    private var tex = 0
    private var uLoops = 0
    private var uTime = 0
    private var uLayer = 0
    var width = 0
        private set
    var height = 0
        private set
    private var frame = 0L

    fun init() {
        program = link(VS, FS)
        uLoops = GLES30.glGetUniformLocation(program, "uLoops")
        uTime = GLES30.glGetUniformLocation(program, "uTime")
        uLayer = GLES30.glGetUniformLocation(program, "uLayer")
        val quad = floatArrayOf(-1f, -1f, 1f, -1f, -1f, 1f, 1f, 1f)
        val fb: FloatBuffer = ByteBuffer.allocateDirect(quad.size * 4).order(ByteOrder.nativeOrder()).asFloatBuffer().put(quad).also { it.position(0) }
        val ids = IntArray(1)
        GLES30.glGenBuffers(1, ids, 0)
        vbo = ids[0]
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, vbo)
        GLES30.glBufferData(GLES30.GL_ARRAY_BUFFER, quad.size * 4, fb, GLES30.GL_STATIC_DRAW)
        // 256×256 的随机纹理，种子固定，每次运行一样。
        val size = 256
        val pixels = ByteBuffer.allocateDirect(size * size * 4)
        val rnd = Random(42)
        for (i in 0 until size * size * 4) pixels.put((rnd.nextInt(256)).toByte())
        pixels.position(0)
        GLES30.glGenTextures(1, ids, 0)
        tex = ids[0]
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, tex)
        GLES30.glTexImage2D(GLES30.GL_TEXTURE_2D, 0, GLES30.GL_RGBA, size, size, 0, GLES30.GL_RGBA, GLES30.GL_UNSIGNED_BYTE, pixels)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_S, GLES30.GL_REPEAT)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_T, GLES30.GL_REPEAT)
    }

    fun resize(w: Int, h: Int) {
        width = w
        height = h
        GLES30.glViewport(0, 0, w, h)
    }

    fun draw() {
        frame++
        GLES30.glClearColor(0f, 0f, 0f, 1f)
        GLES30.glClear(GLES30.GL_COLOR_BUFFER_BIT)
        GLES30.glUseProgram(program)
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, vbo)
        GLES30.glEnableVertexAttribArray(0)
        GLES30.glVertexAttribPointer(0, 2, GLES30.GL_FLOAT, false, 8, 0)
        GLES30.glActiveTexture(GLES30.GL_TEXTURE0)
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, tex)
        GLES30.glUniform1i(uLoops, loops)
        GLES30.glUniform1f(uTime, (frame % 10000) * 0.01f)
        GLES30.glEnable(GLES30.GL_BLEND)
        GLES30.glBlendFunc(GLES30.GL_SRC_ALPHA, GLES30.GL_ONE_MINUS_SRC_ALPHA)
        for (l in 0 until layers) {
            GLES30.glUniform1f(uLayer, l.toFloat())
            GLES30.glDrawArrays(GLES30.GL_TRIANGLE_STRIP, 0, 4)
        }
        GLES30.glDisable(GLES30.GL_BLEND)
    }

    /** 每帧工作量（十亿次着色器循环），用于算力分。 */
    fun workPerFrameG(): Double = loops.toDouble() * layers * width * height / 1e9

    private fun link(vs: String, fs: String): Int {
        val v = compile(GLES30.GL_VERTEX_SHADER, vs)
        val f = compile(GLES30.GL_FRAGMENT_SHADER, fs)
        val p = GLES30.glCreateProgram()
        GLES30.glAttachShader(p, v)
        GLES30.glAttachShader(p, f)
        GLES30.glBindAttribLocation(p, 0, "aPos")
        GLES30.glLinkProgram(p)
        val ok = IntArray(1)
        GLES30.glGetProgramiv(p, GLES30.GL_LINK_STATUS, ok, 0)
        if (ok[0] == 0) throw IllegalStateException("link: " + GLES30.glGetProgramInfoLog(p))
        return p
    }

    private fun compile(type: Int, src: String): Int {
        val s = GLES30.glCreateShader(type)
        GLES30.glShaderSource(s, src)
        GLES30.glCompileShader(s)
        val ok = IntArray(1)
        GLES30.glGetShaderiv(s, GLES30.GL_COMPILE_STATUS, ok, 0)
        if (ok[0] == 0) throw IllegalStateException("shader: " + GLES30.glGetShaderInfoLog(s))
        return s
    }

    companion object {
        private const val VS = """#version 300 es
layout(location = 0) in vec2 aPos;
out vec2 vUv;
void main() {
    vUv = aPos * 0.5 + 0.5;
    gl_Position = vec4(aPos, 0.0, 1.0);
}"""

        private const val FS = """#version 300 es
precision highp float;
uniform sampler2D uTex;
uniform int uLoops;
uniform float uTime;
uniform float uLayer;
in vec2 vUv;
out vec4 outColor;
void main() {
    vec2 uv = vUv;
    float a = uTime + uLayer * 0.37;
    vec4 acc = vec4(0.0);
    for (int i = 0; i < uLoops; i++) {
        a = sin(a * 1.0001 + uv.x * 3.1) * cos(a * 0.9999 + uv.y * 2.7) + float(i) * 0.0001;
        acc += texture(uTex, uv + vec2(a * 0.013, float(i) * 0.0007));
    }
    outColor = vec4(acc.rgb / float(max(uLoops, 1)), 0.35);
}"""

        /** 档位 → (loops, layers)。 */
        fun level(name: String): Pair<Int, Int> = when (name) {
            "low" -> 16 to 2
            "high" -> 160 to 6
            else -> 64 to 4
        }
    }
}

/** 线程安全的帧统计：GL 线程记录每帧完成时间，模块每秒取一次快照。 */
class FrameStats {
    private val intervalsMs = ArrayList<Double>()
    private var lastNs = 0L
    private var framesSec = 0L
    var framesTotal = 0L
        private set

    @Synchronized
    fun frame(nowNs: Long) {
        if (lastNs != 0L) intervalsMs.add((nowNs - lastNs) / 1e6)
        lastNs = nowNs
        framesSec++
        framesTotal++
    }

    /** 渲染暂停（界面不可见）后重新开始时，避免把暂停时间算成一帧。 */
    @Synchronized
    fun resetClock() {
        lastNs = 0L
    }

    data class Snapshot(val frames: Long, val intervalsMs: DoubleArray, val total: Long)

    @Synchronized
    fun take(): Snapshot {
        val s = Snapshot(framesSec, intervalsMs.toDoubleArray(), framesTotal)
        intervalsMs.clear()
        framesSec = 0
        return s
    }
}
