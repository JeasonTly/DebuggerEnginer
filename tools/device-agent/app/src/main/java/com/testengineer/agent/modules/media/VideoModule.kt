package com.testengineer.agent.modules.media

import android.view.SurfaceHolder
import android.view.SurfaceView
import android.widget.FrameLayout
import android.widget.GridLayout
import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DecoderReuseEvaluation
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.guide.GuidePanel
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject

/**
 * 视频播放（Agent 播放器，按播放器单独统计）。Media3 ExoPlayer 循环播放，1–4 路同时解码。
 * plan：files（手机上的路径或 content:// 地址），streams，force_sw，volume。
 */
@OptIn(UnstableApi::class)
class VideoModule(run: AgentRun) : AgentModule(run) {
    override val needsUi: Boolean get() = true

    private val files = run.plan.strList("files")
    private val streams = run.plan.int("streams", 1).coerceIn(1, 4)
    private val forceSw = run.plan.bool("force_sw", false)

    private inner class Stream(val index: Int, val path: String) {
        lateinit var player: ExoPlayer
        var dropped = 0L
        var decoder = ""
        var format = ""
        var hardware: Boolean? = null
        var errors = 0
        var recoveries = 0
        var buffering = 0
        var loops = 0
        var lastLoopAt = 0L
        val loopDurations = ArrayList<Long>()
        var offsetSumUs = 0L
        var offsetFrames = 0L
        var stalls = 0
        var lastPos = -1L
        var samePosSec = 0
        var stalled = false
        var holder: SurfaceHolder? = null
    }

    private val list = ArrayList<Stream>()
    private lateinit var load: CsvLog
    private var host: GuideHost? = null
    private val views = ArrayList<SurfaceView>()

    override fun start() {
        val cols = ArrayList<String>().apply {
            add("elapsed_ms")
            for (i in 0 until streams) addAll(listOf("s${i}_pos_ms", "s${i}_dropped", "s${i}_state", "s${i}_playing", "s${i}_errors"))
        }
        load = CsvLog(run.files, Protocol.LOAD_FILE, cols)
        if (files.isEmpty()) throw IllegalArgumentException("plan.files is empty")
        for (i in 0 until streams) {
            val s = Stream(i, files[i % files.size])
            s.player = buildPlayer(s)
            list += s
        }
        run.status = RunStatus.RUNNING
        run.phase = if (forceSw) "software" else "default"
    }

    private fun buildPlayer(s: Stream): ExoPlayer {
        val rf = DefaultRenderersFactory(run.context).setEnableDecoderFallback(true)
        if (forceSw) {
            rf.setMediaCodecSelector { mime, secure, tunneling ->
                MediaCodecSelector.DEFAULT.getDecoderInfos(mime, secure, tunneling).filter { it.softwareOnly }
            }
        }
        val p = ExoPlayer.Builder(run.context, rf).setLooper(run.workerThread.looper).build()
        p.repeatMode = Player.REPEAT_MODE_ALL
        p.volume = run.plan.double("volume", if (s.index == 0) 1.0 else 0.0).toFloat()
        p.addAnalyticsListener(object : AnalyticsListener {
            override fun onDroppedVideoFrames(eventTime: AnalyticsListener.EventTime, droppedFrames: Int, elapsedMs: Long) {
                s.dropped += droppedFrames
            }

            override fun onVideoDecoderInitialized(eventTime: AnalyticsListener.EventTime, decoderName: String, initializedTimestampMs: Long, initializationDurationMs: Long) {
                s.decoder = decoderName
                s.hardware = MediaCommon.isHardware(decoderName)
                run.events.log("video_decoder", "s${s.index} $decoderName hw=${s.hardware} init_ms=$initializationDurationMs")
            }

            override fun onVideoInputFormatChanged(eventTime: AnalyticsListener.EventTime, format: androidx.media3.common.Format, decoderReuseEvaluation: DecoderReuseEvaluation?) {
                val f = "${format.sampleMimeType} ${format.width}x${format.height} ${format.frameRate}fps"
                if (f != s.format) {
                    s.format = f
                    run.events.log("video_format", "s${s.index} $f")
                }
            }

            override fun onVideoFrameProcessingOffset(eventTime: AnalyticsListener.EventTime, totalProcessingOffsetUs: Long, frameCount: Int) {
                s.offsetSumUs += totalProcessingOffsetUs
                s.offsetFrames += frameCount
            }

            override fun onPlayerError(eventTime: AnalyticsListener.EventTime, error: PlaybackException) {
                s.errors++
                run.count("video_errors")
                run.events.log("video_error", "s${s.index} ${error.errorCodeName} ${error.message}")
                run.worker.postDelayed({
                    s.recoveries++
                    s.player.prepare()
                    s.player.play()
                }, 2000)
            }

            override fun onPlaybackStateChanged(eventTime: AnalyticsListener.EventTime, state: Int) {
                if (state == Player.STATE_BUFFERING) s.buffering++
            }

            override fun onPositionDiscontinuity(eventTime: AnalyticsListener.EventTime, oldPosition: Player.PositionInfo, newPosition: Player.PositionInfo, reason: Int) {
                if (reason == Player.DISCONTINUITY_REASON_AUTO_TRANSITION) {
                    val now = Clock.elapsed()
                    if (s.lastLoopAt > 0) s.loopDurations += now - s.lastLoopAt
                    s.lastLoopAt = now
                    s.loops++
                }
            }

            override fun onRenderedFirstFrame(eventTime: AnalyticsListener.EventTime, output: Any, renderTimeMs: Long) {
                if (s.lastLoopAt == 0L) s.lastLoopAt = Clock.elapsed()
            }
        })
        p.setMediaItem(MediaItem.fromUri(MediaCommon.uriOf(s.path)))
        p.prepare()
        p.play()
        run.events.log("video_start", "s${s.index} ${s.path}")
        return p
    }

    override fun tick(nowElapsed: Long) {
        val row = ArrayList<Any?>()
        row.add(nowElapsed)
        var droppedAll = 0L
        for (s in list) {
            val p = s.player
            val pos = p.currentPosition
            // 卡住：应该在播放（playWhenReady 且 READY），位置 2 秒没动。
            if (p.playWhenReady && p.playbackState == Player.STATE_READY && pos == s.lastPos) {
                s.samePosSec++
                if (s.samePosSec >= 2 && !s.stalled) {
                    s.stalled = true
                    s.stalls++
                    run.events.log("video_stall", "s${s.index} pos=$pos")
                }
            } else {
                s.samePosSec = 0
                s.stalled = false
            }
            s.lastPos = pos
            droppedAll += s.dropped
            row.addAll(listOf(pos, s.dropped, stateName(p.playbackState), p.isPlaying, s.errors))
        }
        load.row(row)
        load.flush()
        run.setCounter("dropped", droppedAll)
        run.setCounter("loops", list.sumOf { it.loops })
        val h = host
        if (h != null) {
            val text = list.joinToString("\n") { run.str(R.string.video_status, it.index + 1, it.dropped, it.loops, it.decoder) }
            run.main.post { if (host === h) h.panel.setStatus(text) }
        }
    }

    override fun stop() {
        list.forEach {
            it.player.stop()
            it.player.release()
        }
        run.main.post { detachUi() }
    }

    override fun attachUi(host: GuideHost) {
        this.host = host
        host.panel.reset()
        host.panel.setMode(GuidePanel.Mode.OVERLAY)
        val grid = GridLayout(host.activity)
        grid.columnCount = if (streams > 1) 2 else 1
        host.content.addView(grid, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        views.clear()
        val dm = host.activity.resources.displayMetrics
        val cols = grid.columnCount
        val rows = (streams + cols - 1) / cols
        for (s in list) {
            val v = SurfaceView(host.activity)
            grid.addView(v, GridLayout.LayoutParams().apply { width = dm.widthPixels / cols; height = dm.heightPixels / rows })
            views += v
            val holder = v.holder
            s.holder = holder
            run.worker.post { s.player.setVideoSurfaceHolder(holder) }
        }
        run.events.log("video_ui", "attached")
    }

    override fun detachUi() {
        if (host == null) return
        for (s in list) {
            val holder = s.holder ?: continue
            s.holder = null
            run.worker.post { s.player.clearVideoSurfaceHolder(holder) }
        }
        views.clear()
        host = null
        run.events.log("video_ui", "detached")
    }

    override fun result(): JSONObject {
        val arr = JSONArray()
        for (s in list) {
            arr.put(
                JSONObject()
                    .put("index", s.index).put("file", s.path).put("decoder", s.decoder)
                    .put("hardware", s.hardware ?: JSONObject.NULL)
                    .put("dropped", s.dropped).put("errors", s.errors).put("recoveries", s.recoveries)
                    .put("buffering", s.buffering).put("stalls", s.stalls).put("loops", s.loops)
                    .put("loopDurationsMs", JSONArray(s.loopDurations.takeLast(500)))
                    .put("avgFrameOffsetUs", if (s.offsetFrames > 0) s.offsetSumUs.toDouble() / s.offsetFrames else JSONObject.NULL),
            )
        }
        return JSONObject().put("player", "agent").put("streams", arr).put("forceSoftware", forceSw)
    }

    private fun stateName(s: Int) = when (s) {
        Player.STATE_IDLE -> "idle"
        Player.STATE_BUFFERING -> "buffering"
        Player.STATE_READY -> "ready"
        Player.STATE_ENDED -> "ended"
        else -> s.toString()
    }
}
