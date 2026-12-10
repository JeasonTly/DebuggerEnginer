package com.testengineer.agent.core

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.AudioTimestamp
import android.os.SystemClock
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.math.max

/**
 * 一轮里共用的一个 AudioRecord。录音分析和录像的音轨同时要麦克风时，只开一个采集，
 * 读到的每一块 PCM 分发给所有订阅者（订阅者在读取线程上收到，需要保留的自己拷一份）。
 * 采样率、声道由第一个申请者决定；后来者参数不同时记事件并沿用已有参数（电脑端会先把两边对齐）。
 */
@SuppressLint("MissingPermission")
class AudioHub private constructor(
    private val key: String,
    val source: Int,
    val rate: Int,
    val channels: Int,
    private val events: EventLog,
) {
    /**
     * 一块 PCM：[buf] 前 [n] 个采样（交错），[bootNs]/[monoNs] 是第一帧的采集时间，
     * 分别在 elapsedRealtimeNanos 和 System.nanoTime 时间轴上（录像按相机时间戳来源选一个）。
     */
    fun interface Listener {
        fun onPcm(buf: ShortArray, n: Int, bootNs: Long, monoNs: Long)
    }

    val record: AudioRecord
    private val listeners = CopyOnWriteArrayList<Listener>()
    @Volatile private var reading = true
    private val thread: Thread
    private var refs = 0

    init {
        val mask = if (channels == 2) AudioFormat.CHANNEL_IN_STEREO else AudioFormat.CHANNEL_IN_MONO
        val minBuf = AudioRecord.getMinBufferSize(rate, mask, AudioFormat.ENCODING_PCM_16BIT)
        val r = AudioRecord.Builder()
            .setAudioSource(source)
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(mask).build())
            .setBufferSizeInBytes(max(minBuf * 4, rate * channels * 2 / 5))
            .build()
        if (r.state != AudioRecord.STATE_INITIALIZED) {
            r.release()
            throw IllegalStateException("AudioRecord not initialized")
        }
        record = r
        r.startRecording()
        events.log("audio_hub_start", "source=$source rate=$rate ch=$channels session=${r.audioSessionId}")
        thread = Thread({ loop() }, "audio-hub").apply { start() }
    }

    fun add(l: Listener) = listeners.add(l)

    fun remove(l: Listener) = listeners.remove(l)

    private fun loop() {
        val buf = ShortArray(rate / 50 * channels)
        val ts = AudioTimestamp()
        var frames = 0L
        // 帧位置到时间的对齐点，每 50 块（约 1 秒）用 AudioRecord 时间戳校一次。
        var refFrame = -1L
        var refBoot = 0L
        var refMono = 0L
        var block = 0
        while (reading) {
            val n = record.read(buf, 0, buf.size)
            if (n < 0) {
                events.log("record_read_error", n.toString())
                Thread.sleep(100)
                continue
            }
            if (n == 0) continue
            val count = n / channels
            if (block++ % 50 == 0) {
                if (record.getTimestamp(ts, AudioTimestamp.TIMEBASE_BOOTTIME) == AudioRecord.SUCCESS) {
                    val boot = ts.nanoTime
                    val pos = ts.framePosition
                    // 两个时间轴的差在一次运行里基本不变，用当前差换算。
                    refMono = boot - (SystemClock.elapsedRealtimeNanos() - System.nanoTime())
                    refBoot = boot
                    refFrame = pos
                }
            }
            val bootNs: Long
            val monoNs: Long
            if (refFrame >= 0) {
                val d = (frames - refFrame) * 1_000_000_000L / rate
                bootNs = refBoot + d
                monoNs = refMono + d
            } else {
                // 还没有时间戳：按读完的时刻倒推这一块的时长。
                val dur = count * 1_000_000_000L / rate
                bootNs = SystemClock.elapsedRealtimeNanos() - dur
                monoNs = System.nanoTime() - dur
            }
            frames += count
            for (l in listeners) {
                try {
                    l.onPcm(buf, n, bootNs, monoNs)
                } catch (e: Exception) {
                    events.log("audio_hub_listener_error", "${e.javaClass.simpleName}: ${e.message}")
                }
            }
        }
    }

    private fun shutdown() {
        reading = false
        thread.join(1500)
        try { record.stop() } catch (_: IllegalStateException) {}
        record.release()
        events.log("audio_hub_stop", "")
    }

    companion object {
        private val hubs = HashMap<String, AudioHub>()

        /** 取得（必要时创建）这一轮的共享采集。每次 acquire 都要配一次 [release]。 */
        @Synchronized
        fun acquire(key: String, source: Int, rate: Int, channels: Int, events: EventLog): AudioHub {
            val hub = hubs[key] ?: AudioHub(key, source, rate, channels, events).also { hubs[key] = it }
            if (hub.rate != rate || hub.channels != channels) {
                events.log("audio_hub_mismatch", "want rate=$rate ch=$channels, using rate=${hub.rate} ch=${hub.channels}")
            }
            hub.refs++
            return hub
        }

        @Synchronized
        fun release(hub: AudioHub) {
            hub.refs--
            if (hub.refs <= 0) {
                hubs.remove(hub.key)
                hub.shutdown()
            }
        }
    }
}
