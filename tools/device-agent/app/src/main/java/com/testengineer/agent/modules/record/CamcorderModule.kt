package com.testengineer.agent.modules.record

import android.annotation.SuppressLint
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.CaptureResult
import android.hardware.camera2.TotalCaptureResult
import android.media.MediaExtractor
import android.media.MediaFormat
import android.media.MediaRecorder
import android.os.Build
import android.util.Range
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.modules.AgentModule
import com.testengineer.agent.modules.camera.CameraUtil
import org.json.JSONObject
import java.io.File
import kotlin.math.roundToLong

/**
 * 录像：Camera2 直接控制相机 + MediaRecorder 分段录制，不依赖厂商相机应用。
 * 用每帧 SENSOR_TIMESTAMP 统计实际帧率，相邻帧间隔超过标称间隔 1.5 倍记丢帧；
 * 每段录完用 MediaExtractor 回读时长、帧数、码率；相机出错时重新打开并记录恢复耗时。
 * plan：camera_id，width，height，fps，codec=h264|hevc，bitrate，segment_s（300），keep（3），audio。
 */
@SuppressLint("MissingPermission")
class CamcorderModule(run: AgentRun) : AgentModule(run) {
    private val cm = run.context.getSystemService(CameraManager::class.java)
    private val cameraId = run.plan.str("camera_id", "").ifEmpty { CameraUtil.defaultId(cm) ?: "0" }
    private val width = run.plan.int("width", 1920)
    private val height = run.plan.int("height", 1080)
    private val fps = run.plan.int("fps", 30)
    private val codec = run.plan.str("codec", "h264")
    private val bitrate = run.plan.int("bitrate", (width.toLong() * height * fps / 7).toInt().coerceAtMost(60_000_000))
    private val segmentMs = run.plan.long("segment_s", 300).coerceAtLeast(10) * 1000
    private val keep = run.plan.int("keep", 3).coerceAtLeast(1)
    private val audio = run.plan.bool("audio", false)
    private val nominalNs = 1_000_000_000L / fps

    private lateinit var load: CsvLog
    private lateinit var segCsv: CsvLog
    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var recorder: MediaRecorder? = null
    private var segFile: File? = null
    private var segIndex = 0
    private var segStart = 0L
    private var recording = false
    private var stopping = false

    private var lastTsNs = 0L
    private var framesSec = 0
    private var framesTotal = 0L
    private var dropped = 0L
    private var segFrames = 0L
    private var segDropped = 0L
    private var errors = 0
    private var errorAt = 0L
    private val recoveries = ArrayList<Long>()
    private var segmentsOk = 0
    private var segmentsBad = 0

    private val segmentEnd = Runnable { rotate() }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "fps_actual", "dropped_total", "segment", "recording", "errors"))
        segCsv = CsvLog(run.files, "rec/segments.csv", listOf("index", "file", "ok", "duration_ms", "frames", "fps", "bitrate_kbps", "size_bytes", "camera_frames", "camera_dropped", "error"))
        run.files.atomicWrite("cameras.json", CameraUtil.inventory(cm).toString(1))
        run.status = RunStatus.RUNNING
        openCamera()
    }

    private fun openCamera() {
        if (stopping) return
        try {
            cm.openCamera(cameraId, object : CameraDevice.StateCallback() {
                override fun onOpened(d: CameraDevice) {
                    device = d
                    run.events.log("camera_opened", cameraId)
                    try {
                        startSegment()
                    } catch (e: Exception) {
                        run.error("segment_start", e)
                        abortSegment("start_failed")
                        scheduleReopen()
                    }
                }

                override fun onDisconnected(d: CameraDevice) = onCameraError("disconnected", d)
                override fun onError(d: CameraDevice, error: Int) = onCameraError("error_$error", d)
            }, run.worker)
        } catch (e: Exception) {
            run.error("open_camera", e)
            scheduleReopen()
        }
    }

    private fun onCameraError(what: String, d: CameraDevice) {
        errors++
        run.count("camera_errors")
        run.events.log("camera_$what", cameraId)
        if (errorAt == 0L) errorAt = Clock.elapsed()
        abortSegment(what)
        d.close()
        device = null
        scheduleReopen()
    }

    private fun scheduleReopen() {
        if (!stopping) run.worker.postDelayed({ openCamera() }, 1000)
    }

    private fun newRecorder(): MediaRecorder = if (Build.VERSION.SDK_INT >= 31) MediaRecorder(run.context) else @Suppress("DEPRECATION") MediaRecorder()

    private fun startSegment() {
        val d = device ?: return
        segIndex++
        run.files.keepLatest("rec", "video-", keep - 1)
        val f = run.files.file("rec/video-%05d.mp4".format(segIndex))
        segFile = f
        val r = newRecorder()
        try {
            if (audio) r.setAudioSource(MediaRecorder.AudioSource.CAMCORDER)
            r.setVideoSource(MediaRecorder.VideoSource.SURFACE)
            r.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4)
            r.setOutputFile(f.absolutePath)
            r.setVideoEncoder(if (codec == "hevc") MediaRecorder.VideoEncoder.HEVC else MediaRecorder.VideoEncoder.H264)
            if (audio) r.setAudioEncoder(MediaRecorder.AudioEncoder.AAC)
            r.setVideoSize(width, height)
            r.setVideoFrameRate(fps)
            r.setVideoEncodingBitRate(bitrate)
            r.prepare()
        } catch (e: Exception) {
            r.release()
            run.error("recorder_prepare", e)
            segmentsBad++
            run.requestFinish(com.testengineer.agent.core.EndReason.ERROR)
            return
        }
        recorder = r
        segFrames = 0
        segDropped = 0
        lastTsNs = 0
        try {
            CameraUtil.createSession(d, listOf(r.surface), run.worker, object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(s: CameraCaptureSession) {
                session = s
                try {
                    val req = d.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                        addTarget(r.surface)
                        set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, Range(fps, fps))
                    }.build()
                    s.setRepeatingRequest(req, frameCb, run.worker)
                    r.start()
                    recording = true
                    segStart = Clock.elapsed()
                    run.events.log("segment_start", "${segIndex} ${f.name}")
                    run.worker.postDelayed(segmentEnd, segmentMs)
                } catch (e: Exception) {
                    run.error("segment_start", e)
                    abortSegment("start_failed")
                    scheduleReopen()
                }
            }

            override fun onConfigureFailed(s: CameraCaptureSession) {
                run.events.log("session_configure_failed", "")
                abortSegment("configure_failed")
                errors++
                scheduleReopen()
            }
        })
        } catch (e: Exception) {
            run.error("segment_start", e)
            abortSegment("start_failed")
            scheduleReopen()
        }
    }

    private val frameCb = object : CameraCaptureSession.CaptureCallback() {
        override fun onCaptureCompleted(s: CameraCaptureSession, request: CaptureRequest, result: TotalCaptureResult) {
            // 切段时旧会话可能还有迟到的回调，不能把两段之间的间隔算成丢帧。
            if (s !== session) return
            val ts = result.get(CaptureResult.SENSOR_TIMESTAMP) ?: return
            if (errorAt > 0) {
                recoveries += Clock.elapsed() - errorAt
                run.events.log("camera_recovered", "after_ms=${Clock.elapsed() - errorAt}")
                errorAt = 0
            }
            if (lastTsNs > 0) {
                val d = ts - lastTsNs
                if (d > nominalNs * 3 / 2) {
                    val missed = (d.toDouble() / nominalNs).roundToLong() - 1
                    dropped += missed.coerceAtLeast(1)
                    segDropped += missed.coerceAtLeast(1)
                }
            }
            lastTsNs = ts
            framesSec++
            framesTotal++
            segFrames++
        }
    }

    private fun rotate() {
        finishSegment()
        startSegment()
    }

    private fun finishSegment() {
        run.worker.removeCallbacks(segmentEnd)
        val r = recorder ?: return
        val f = segFile
        try { session?.stopRepeating() } catch (_: Exception) {}
        var err = ""
        try {
            r.stop()
        } catch (e: RuntimeException) {
            err = "stop_failed"
        }
        r.release()
        recorder = null
        try { session?.close() } catch (_: Exception) {}
        session = null
        recording = false
        if (f != null) verify(f, err)
    }

    private fun abortSegment(why: String) {
        run.worker.removeCallbacks(segmentEnd)
        recorder?.let {
            try { it.stop() } catch (_: RuntimeException) {}
            it.release()
        }
        recorder = null
        try { session?.close() } catch (_: Exception) {}
        session = null
        if (recording) segFile?.let { verify(it, why) }
        recording = false
    }

    /** 回读这一段：时长、视频帧数、码率。 */
    private fun verify(f: File, err: String) {
        var ok = false
        var durMs = 0L
        var frames = 0L
        try {
            val ex = MediaExtractor()
            ex.setDataSource(f.absolutePath)
            for (i in 0 until ex.trackCount) {
                val fmt = ex.getTrackFormat(i)
                if (fmt.getString(MediaFormat.KEY_MIME)?.startsWith("video/") == true) {
                    durMs = if (fmt.containsKey(MediaFormat.KEY_DURATION)) fmt.getLong(MediaFormat.KEY_DURATION) / 1000 else 0
                    ex.selectTrack(i)
                    while (ex.sampleTrackIndex >= 0) {
                        frames++
                        ex.advance()
                    }
                    ok = frames > 0
                }
            }
            ex.release()
        } catch (e: Exception) {
            run.events.log("segment_verify_failed", "${f.name} ${e.message}")
        }
        val size = f.length()
        if (ok) segmentsOk++ else segmentsBad++
        segCsv.row(listOf(segIndex, f.name, ok, durMs, frames, if (durMs > 0) frames * 1000.0 / durMs else null, if (durMs > 0) size * 8.0 / durMs else null, size, segFrames, segDropped, err))
        segCsv.flush()
        run.events.log("segment_end", "${f.name} ok=$ok frames=$frames dur_ms=$durMs")
        run.setCounter("segments_ok", segmentsOk)
        run.setCounter("segments_bad", segmentsBad)
    }

    override fun tick(nowElapsed: Long) {
        load.row(listOf(nowElapsed, framesSec, dropped, segIndex, recording, errors))
        load.flush()
        run.setCounter("fps_actual", framesSec)
        run.setCounter("dropped", dropped)
        framesSec = 0
    }

    override fun stop() {
        stopping = true
        finishSegment()
        device?.close()
        device = null
    }

    override fun result(): JSONObject = JSONObject()
        .put("cameraId", cameraId).put("width", width).put("height", height).put("fps", fps).put("codec", codec).put("bitrate", bitrate)
        .put("segments", segIndex).put("segmentsOk", segmentsOk).put("segmentsBad", segmentsBad)
        .put("framesTotal", framesTotal).put("dropped", dropped)
        .put("errors", errors).put("recoveriesMs", org.json.JSONArray(recoveries))
}
