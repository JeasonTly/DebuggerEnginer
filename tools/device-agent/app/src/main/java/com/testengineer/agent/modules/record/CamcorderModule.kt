package com.testengineer.agent.modules.record

import android.annotation.SuppressLint
import android.graphics.ImageFormat
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.CaptureResult
import android.hardware.camera2.TotalCaptureResult
import android.media.ImageReader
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
 * 边录边拍：snapshot_interval_s > 0 时在同一个相机会话里多挂一个 JPEG Surface，按间隔用 TEMPLATE_VIDEO_SNAPSHOT 抓拍，
 * 不另开相机（同一应用重复打开同一摄像头会互相挤掉）。JPEG 默认取不超过录像分辨率的尺寸，这是 LIMITED 级别保证支持的组合。
 * 结果写 camera-stress.csv（和拍照模块同格式）；snapshot_keep_all=false 时每小时只保留第一张成功的原图，true 时每张都保留。keep=0 时录像段全部保留。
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
    /** 保留最近几段；0 表示全部保留。 */
    private val keep = run.plan.int("keep", 3).coerceAtLeast(0)
    private val audio = run.plan.bool("audio", false)
    private val nominalNs = 1_000_000_000L / fps
    /**
     * audio_shared=true：同一轮还有录音，麦克风只开一个共享采集，录像用 MediaCodec + MediaMuxer 自己封装音轨，
     * 采样率、声道跟共享采集一致（电脑端把录音的采样率设成和录像相同）。
     */
    private val sharedAudio = audio && run.plan.bool("audio_shared", false)
    private val audioRate = run.plan.int("audio_rate", 48000)
    private val audioChannels = run.plan.int("audio_channels", 1).coerceIn(1, 2)
    private var hub: com.testengineer.agent.core.AudioHub? = null
    private var mux: MuxSegment? = null
    private var recSurface: android.view.Surface? = null
    private var bootTimestamps = true
    private val snapshotMs = run.plan.long("snapshot_interval_s", 0) * 1000
    private val snapshotKeepAll = run.plan.bool("snapshot_keep_all", false)
    private var snapshotOn = snapshotMs > 0
    private var jpeg: ImageReader? = null
    private var snapCsv: CsvLog? = null
    private var snapSeq = 0
    private var snapOk = 0
    private var snapFails = 0
    private var snapToken = 0
    private var lastKeptHour = -1L
    private var snapSize = ""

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
        segCsv = CsvLog(run.files, "rec/segments.csv", listOf("index", "file", "ok", "duration_ms", "frames", "fps", "bitrate_kbps", "size_bytes", "camera_frames", "camera_dropped", "error", "audio_ms"))
        run.files.atomicWrite("cameras.json", CameraUtil.inventory(cm).toString(1))
        if (snapshotOn) setupSnapshots()
        if (sharedAudio) {
            hub = com.testengineer.agent.core.AudioHub.acquire(run.runId, MediaRecorder.AudioSource.CAMCORDER, audioRate, audioChannels, run.events)
            // 相机时间戳是开机时间轴时，音频也取开机时间，否则取单调时间。
            bootTimestamps = cm.getCameraCharacteristics(cameraId).get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE) ==
                CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME
            run.events.log("camcorder_shared_audio", "rate=${hub?.rate} ch=${hub?.channels} boot_ts=$bootTimestamps")
        }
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
        // 快到截止时间或已经在停止：不再开新段，免得留下一个空文件被记成不可读。
        if (stopping) return
        val remaining = run.remainingMs()
        if (remaining in 0..2000) return
        segIndex++
        if (keep > 0) run.files.keepLatest("rec", "video-", keep - 1)
        val f = run.files.file("rec/video-%05d.mp4".format(segIndex))
        segFile = f
        val h = hub
        if (h != null) {
            try {
                val m = MuxSegment(f, width, height, fps, bitrate, codec == "hevc", h, 128_000, bootTimestamps, run.events)
                mux = m
                recSurface = m.surface
            } catch (e: Exception) {
                run.error("mux_prepare", e)
                segmentsBad++
                run.requestFinish(com.testengineer.agent.core.EndReason.ERROR)
                return
            }
        } else {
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
            recSurface = r.surface
        }
        val target = recSurface!!
        segFrames = 0
        segDropped = 0
        lastTsNs = 0
        val withJpeg = snapshotOn && jpeg != null
        val surfaces = listOfNotNull(target, if (withJpeg) jpeg?.surface else null)
        try {
            CameraUtil.createSession(d, surfaces, run.worker, object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(s: CameraCaptureSession) {
                if (stopping || device !== d) {
                    try { s.close() } catch (_: Exception) {}
                    return
                }
                session = s
                try {
                    val req = d.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                        addTarget(target)
                        set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, Range(fps, fps))
                    }.build()
                    s.setRepeatingRequest(req, frameCb, run.worker)
                    recorder?.start()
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
                if (withJpeg) {
                    // 这台机器不支持录像 + JPEG 的组合：关掉抓拍，只录像。
                    run.events.log("snapshot_unsupported", "${width}x${height} + jpeg $snapSize")
                    snapshotOn = false
                    abortSegment("configure_failed_with_jpeg")
                    run.worker.post { startSegment() }
                    return
                }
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

    private fun setupSnapshots() {
        val map = cm.getCameraCharacteristics(cameraId).get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
        val sizes = map?.getOutputSizes(ImageFormat.JPEG)?.sortedByDescending { it.width.toLong() * it.height } ?: emptyList()
        if (sizes.isEmpty()) {
            snapshotOn = false
            run.events.log("snapshot_unsupported", "no jpeg sizes")
            return
        }
        val area = width.toLong() * height
        val sameAspect = sizes.filter { it.width.toLong() * height == it.height.toLong() * width }
        val pick = sameAspect.firstOrNull { it.width.toLong() * it.height <= area } ?: sizes.firstOrNull { it.width.toLong() * it.height <= area } ?: sizes.last()
        snapSize = "${pick.width}x${pick.height}"
        jpeg = ImageReader.newInstance(pick.width, pick.height, ImageFormat.JPEG, 2)
        snapCsv = CsvLog(run.files, "camera-stress.csv", listOf("elapsed_ms", "camera", "open_ms", "latency_ms", "ok", "error", "kept", "file"))
        run.events.log("snapshot_enabled", "interval_ms=$snapshotMs size=$snapSize")
        run.worker.postDelayed(snapshotTick, snapshotMs.coerceAtLeast(3000))
    }

    private val snapshotTick = Runnable { takeSnapshot() }

    /** 录像会话里抓拍一张：请求同时送到录像 Surface，录像不断帧。 */
    private fun takeSnapshot() {
        if (stopping) return
        val d = device
        val s = session
        val r = recSurface
        val jr = jpeg
        if (!snapshotOn || d == null || s == null || r == null || jr == null || !recording) {
            // 正在切段或相机恢复中，稍后再试，不记失败。
            if (snapshotOn) run.worker.postDelayed(snapshotTick, 1000)
            return
        }
        val token = ++snapToken
        val t0 = Clock.elapsed()
        var bytes: ByteArray? = null
        var gotResult = false
        var finished = false
        fun finish(err: String?) {
            if (finished || token != snapToken) return
            if (err == null && (bytes == null || !gotResult)) return
            finished = true
            jr.setOnImageAvailableListener(null, null)
            recordSnapshot(bytes, Clock.elapsed() - t0, err)
            if (!stopping && snapshotOn) run.worker.postDelayed(snapshotTick, snapshotMs)
        }
        try { jr.acquireLatestImage()?.close() } catch (_: Exception) {}
        jr.setOnImageAvailableListener({ rd ->
            try {
                rd.acquireNextImage()?.use { img ->
                    val buf = img.planes[0].buffer
                    bytes = ByteArray(buf.remaining()).also { buf.get(it) }
                }
                finish(null)
            } catch (e: Exception) {
                finish("image_${e.javaClass.simpleName}")
            }
        }, run.worker)
        try {
            val req = d.createCaptureRequest(CameraDevice.TEMPLATE_VIDEO_SNAPSHOT).apply {
                addTarget(r)
                addTarget(jr.surface)
                set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, Range(fps, fps))
                set(CaptureRequest.JPEG_QUALITY, 95.toByte())
            }.build()
            s.capture(req, object : CameraCaptureSession.CaptureCallback() {
                override fun onCaptureCompleted(cs: CameraCaptureSession, request: CaptureRequest, result: TotalCaptureResult) {
                    // 这一帧也进了录像，丢帧统计要算上它。
                    frameCb.onCaptureCompleted(cs, request, result)
                    gotResult = true
                    finish(null)
                }

                override fun onCaptureFailed(cs: CameraCaptureSession, request: CaptureRequest, failure: android.hardware.camera2.CaptureFailure) {
                    finish("capture_failed_${failure.reason}")
                }
            }, run.worker)
        } catch (e: Exception) {
            finish("capture_exception_${e.javaClass.simpleName}")
        }
        run.worker.postDelayed({ finish("timeout") }, 10_000)
    }

    private fun recordSnapshot(jpegBytes: ByteArray?, latencyMs: Long, err: String?) {
        snapSeq++
        val ok = jpegBytes != null && err == null
        var file = ""
        if (ok) {
            snapOk++
            val hour = (Clock.elapsed() - run.startedElapsedMs) / 3_600_000
            if (snapshotKeepAll || hour != lastKeptHour) {
                lastKeptHour = hour
                file = "photos/snap-%05d.jpg".format(snapSeq)
                run.files.file(file).writeBytes(jpegBytes!!)
            }
        } else {
            snapFails++
            run.events.log("snapshot_failed", err ?: "")
        }
        snapCsv?.row(listOf(Clock.elapsed(), cameraId, null, latencyMs, ok, err ?: "", file.isNotEmpty(), file))
        snapCsv?.flush()
        run.setCounter("snapshots", snapOk)
        run.setCounter("snapshot_fails", snapFails)
    }

    private fun rotate() {
        finishSegment()
        startSegment()
    }

    private fun finishSegment() {
        run.worker.removeCallbacks(segmentEnd)
        val r = recorder
        val m = mux
        if (r == null && m == null) return
        val f = segFile
        if (!recording) {
            // 会话还没配好就要结束：这一段没有开始录，丢掉文件，不计入片段。
            try { r?.release() } catch (_: Exception) {}
            m?.stop()
            recorder = null
            mux = null
            recSurface = null
            try { session?.close() } catch (_: Exception) {}
            session = null
            f?.delete()
            segIndex--
            return
        }
        try { session?.stopRepeating() } catch (_: Exception) {}
        var err = ""
        if (r != null) {
            try {
                r.stop()
            } catch (e: RuntimeException) {
                err = "stop_failed"
            }
            r.release()
        }
        if (m != null) err = m.stop()
        recorder = null
        mux = null
        recSurface = null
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
        mux?.stop()
        mux = null
        recSurface = null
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
        var audioMs: Long? = null
        try {
            val ex = MediaExtractor()
            ex.setDataSource(f.absolutePath)
            for (i in 0 until ex.trackCount) {
                val fmt = ex.getTrackFormat(i)
                if (fmt.getString(MediaFormat.KEY_MIME)?.startsWith("audio/") == true) {
                    audioMs = if (fmt.containsKey(MediaFormat.KEY_DURATION)) fmt.getLong(MediaFormat.KEY_DURATION) / 1000 else 0
                }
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
        segCsv.row(listOf(segIndex, f.name, ok, durMs, frames, if (durMs > 0) frames * 1000.0 / durMs else null, if (durMs > 0) size * 8.0 / durMs else null, size, segFrames, segDropped, err, audioMs))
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
        run.worker.removeCallbacks(snapshotTick)
        snapToken++
        finishSegment()
        device?.close()
        device = null
        jpeg?.close()
        jpeg = null
        hub?.let { com.testengineer.agent.core.AudioHub.release(it) }
        hub = null
    }

    override fun result(): JSONObject = JSONObject()
        .put("cameraId", cameraId).put("width", width).put("height", height).put("fps", fps).put("codec", codec).put("bitrate", bitrate)
        .put("segments", segIndex).put("segmentsOk", segmentsOk).put("segmentsBad", segmentsBad)
        .put("framesTotal", framesTotal).put("dropped", dropped)
        .put("errors", errors).put("recoveriesMs", org.json.JSONArray(recoveries))
        .put("audio", audio).put("keep", keep).put("sharedAudio", sharedAudio)
        .put("videoDir", run.files.file("rec").absolutePath)
        .apply {
            if (snapshotMs > 0) {
                put("snapshots", snapOk).put("snapshotFails", snapFails).put("snapshotSize", snapSize)
                put("snapshotKeepAll", snapshotKeepAll)
                put("photoDir", run.files.file("photos").absolutePath)
            }
        }
}
