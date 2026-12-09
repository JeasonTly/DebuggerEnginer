package com.testengineer.agent.modules.media

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import kotlin.math.PI
import kotlin.math.sin

/**
 * 不需要媒体文件的持续音频：AudioTrack 流式播放正弦波，断续次数取 getUnderrunCount()。
 * 用于没有指定文件的音频播放、蓝牙耳机播放。
 */
class ToneTrack(private val freqHz: Double = 440.0, private val volume: Float = 0.3f, private val rate: Int = 48000) {
    private var track: AudioTrack? = null
    private var thread: Thread? = null
    @Volatile private var running = false
    @Volatile var framesWritten = 0L
        private set

    fun start() {
        val minBuf = AudioTrack.getMinBufferSize(rate, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT)
        val t = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
            .setBufferSizeInBytes(minBuf * 2)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .build()
        track = t
        t.setVolume(volume)
        t.play()
        running = true
        thread = Thread({
            val frames = rate / 50
            val buf = ShortArray(frames * 2)
            var phase = 0.0
            val step = 2 * PI * freqHz / rate
            while (running) {
                for (i in 0 until frames) {
                    val s = (sin(phase) * Short.MAX_VALUE * 0.8).toInt().toShort()
                    buf[2 * i] = s
                    buf[2 * i + 1] = s
                    phase += step
                    if (phase > 2 * PI) phase -= 2 * PI
                }
                val w = t.write(buf, 0, buf.size)
                if (w > 0) framesWritten += w / 2 else if (w < 0) break
            }
        }, "tone-track").apply { start() }
    }

    val underruns: Int get() = track?.underrunCount ?: 0

    val routedDevice: String get() = track?.routedDevice?.let { "${it.type}:${it.productName}" } ?: ""

    /** 播放头位置（帧）。 */
    val playbackFrames: Long get() = (track?.playbackHeadPosition?.toLong() ?: 0L) and 0xffffffffL

    fun stop() {
        running = false
        thread?.join(1000)
        track?.let {
            try { it.stop() } catch (_: IllegalStateException) {}
            it.release()
        }
        track = null
    }
}
