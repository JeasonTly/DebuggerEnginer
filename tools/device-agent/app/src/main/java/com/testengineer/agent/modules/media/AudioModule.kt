package com.testengineer.agent.modules.media

import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject

/**
 * 音频播放（Agent 播放器）。有 files 时用 ExoPlayer 循环播放，没有时播放正弦波（AudioTrack）。
 * 统计本播放器的断续次数和时间点、播放进度与实际时间的偏差、输出设备变化。
 * plan：files，output=default|speaker|headset，volume。
 */
@OptIn(UnstableApi::class)
class AudioModule(run: AgentRun) : AgentModule(run) {
    private val files = run.plan.strList("files")
    private val output = run.plan.str("output", "default")
    private val am = run.context.getSystemService(AudioManager::class.java)
    private lateinit var load: CsvLog
    private var player: ExoPlayer? = null
    private var tone: ToneTrack? = null

    private var underruns = 0L
    private val underrunTimes = ArrayList<Long>()
    private var errors = 0
    private var deviceChanges = 0
    private var lastPos = -1L
    private var lastTickAt = 0L
    private var playedMs = 0.0
    private var wallMs = 0.0
    private var lastToneFrames = 0L
    private var lastToneUnderruns = 0

    private val deviceCb = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>) = logDevices("audio_device_added", addedDevices)
        override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>) = logDevices("audio_device_removed", removedDevices)
    }
    private var deviceCbArmed = false

    private fun logDevices(type: String, list: Array<out AudioDeviceInfo>) {
        val outs = list.filter { it.isSink }
        if (outs.isEmpty() || !deviceCbArmed) return
        deviceChanges++
        run.count("audio_device_changes")
        run.events.log(type, outs.joinToString(" ") { "${it.type}:${it.productName}" })
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "engine", "pos_ms", "playing", "underruns", "drift_ms", "route"))
        am.registerAudioDeviceCallback(deviceCb, run.worker)
        run.worker.postDelayed({ deviceCbArmed = true }, 1000) // 注册时会把已有设备回调一遍，忽略
        if (files.isEmpty()) {
            tone = ToneTrack(volume = run.plan.double("volume", 0.3).toFloat()).also { it.start() }
            run.phase = "tone"
        } else {
            run.phase = "exo"
            val p = ExoPlayer.Builder(run.context).setLooper(run.workerThread.looper).build()
            p.repeatMode = Player.REPEAT_MODE_ALL
            p.volume = run.plan.double("volume", 1.0).toFloat()
            preferredDevice()?.let { p.setPreferredAudioDevice(it) }
            p.addAnalyticsListener(object : AnalyticsListener {
                override fun onAudioUnderrun(eventTime: AnalyticsListener.EventTime, bufferSize: Int, bufferSizeMs: Long, elapsedSinceLastFeedMs: Long) {
                    underruns++
                    underrunTimes += Clock.elapsed()
                    run.events.log("audio_underrun", "buffer_ms=$bufferSizeMs since_feed_ms=$elapsedSinceLastFeedMs")
                }

                override fun onAudioDecoderInitialized(eventTime: AnalyticsListener.EventTime, decoderName: String, initializedTimestampMs: Long, initializationDurationMs: Long) {
                    run.events.log("audio_decoder", decoderName)
                }

                override fun onPlayerError(eventTime: AnalyticsListener.EventTime, error: PlaybackException) {
                    errors++
                    run.events.log("audio_error", "${error.errorCodeName} ${error.message}")
                    run.worker.postDelayed({ p.prepare(); p.play() }, 2000)
                }
            })
            p.setMediaItems(files.map { MediaItem.fromUri(MediaCommon.uriOf(it)) })
            p.prepare()
            p.play()
            player = p
        }
        run.status = RunStatus.RUNNING
    }

    private fun preferredDevice(): AudioDeviceInfo? {
        val outs = am.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
        return when (output) {
            "speaker" -> outs.firstOrNull { it.type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER }
            "headset" -> outs.firstOrNull {
                it.type in setOf(AudioDeviceInfo.TYPE_WIRED_HEADSET, AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_BLUETOOTH_A2DP, AudioDeviceInfo.TYPE_USB_HEADSET)
            }
            else -> null
        }.also { if (output != "default" && it == null) run.events.log("audio_output_missing", output) }
    }

    override fun tick(nowElapsed: Long) {
        val dt = if (lastTickAt > 0) (nowElapsed - lastTickAt).toDouble() else 0.0
        lastTickAt = nowElapsed
        val p = player
        val t = tone
        var pos = 0L
        var playing = false
        var route = ""
        if (p != null) {
            pos = p.currentPosition
            playing = p.isPlaying
            if (playing && lastPos >= 0) {
                val dur = p.duration.takeIf { it > 0 } ?: 0L
                val delta = if (pos >= lastPos) pos - lastPos else (dur - lastPos).coerceAtLeast(0) + pos
                playedMs += delta
                wallMs += dt
            }
            lastPos = pos
        } else if (t != null) {
            val frames = t.playbackFrames
            playing = true
            if (lastToneFrames > 0) {
                playedMs += (frames - lastToneFrames) * 1000.0 / 48000
                wallMs += dt
            }
            lastToneFrames = frames
            pos = frames * 1000 / 48000
            route = t.routedDevice
            val u = t.underruns
            if (u > lastToneUnderruns) {
                repeat(u - lastToneUnderruns) { underrunTimes += nowElapsed }
                underruns += u - lastToneUnderruns
                run.events.log("audio_underrun", "count=$u")
                lastToneUnderruns = u
            }
        }
        val drift = playedMs - wallMs
        load.row(listOf(nowElapsed, if (p != null) "exo" else "tone", pos, playing, underruns, drift, route))
        load.flush()
        run.setCounter("underruns", underruns)
        run.setCounter("drift_ms", drift)
    }

    override fun stop() {
        am.unregisterAudioDeviceCallback(deviceCb)
        player?.let { it.stop(); it.release() }
        tone?.stop()
    }

    override fun result(): JSONObject = JSONObject()
        .put("player", "agent")
        .put("engine", if (player != null) "exo" else "tone")
        .put("output", output)
        .put("underruns", underruns)
        .put("underrunElapsedMs", JSONArray(underrunTimes.takeLast(1000)))
        .put("driftMs", playedMs - wallMs)
        .put("errors", errors)
        .put("deviceChanges", deviceChanges)
}
