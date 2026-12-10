package com.testengineer.agent.modules.camera

import android.annotation.SuppressLint
import android.graphics.ImageFormat
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.CaptureResult
import android.hardware.camera2.TotalCaptureResult
import android.hardware.camera2.params.ColorSpaceTransform
import android.hardware.camera2.params.RggbChannelVector
import android.media.ImageReader
import android.util.Size
import android.view.Surface
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock

/**
 * 一个打开的摄像头：分析用 YUV 流（640×480 左右）+ JPEG 流 + 可选的预览 Surface。
 * 所有回调都在 run.worker 线程上。
 */
@SuppressLint("MissingPermission")
class CameraRig(private val run: AgentRun, private val cm: CameraManager, val id: String, private val maxMp: Double) {
    val chars: CameraCharacteristics = cm.getCameraCharacteristics(id)
    val manualSensor: Boolean = chars.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)?.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR) == true
    val manualPost: Boolean = chars.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)?.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_POST_PROCESSING) == true
    val jpegSize: Size
    private val yuvSize: Size

    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var yuv: ImageReader? = null
    private var jpeg: ImageReader? = null
    var preview: Surface? = null
        private set
    @Volatile var lastResult: TotalCaptureResult? = null
        private set
    @Volatile var luma: LumaStats.Result? = null
        private set
    private var lastAnalysis = 0L
    var locked: LockedParams? = null
    var onError: ((String) -> Unit)? = null
    @Volatile var isOpen = false
        private set

    data class LockedParams(val exposureNs: Long?, val iso: Int?, val boost: Int?, val focus: Float?, val gains: RggbChannelVector?, val transform: ColorSpaceTransform?, val manual: Boolean)

    init {
        val map = chars.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)!!
        val jpegs = map.getOutputSizes(ImageFormat.JPEG).sortedByDescending { it.width.toLong() * it.height }
        jpegSize = jpegs.firstOrNull { it.width.toLong() * it.height <= maxMp * 1e6 } ?: jpegs.last()
        val yuvs = map.getOutputSizes(ImageFormat.YUV_420_888)
        yuvSize = yuvs.filter { it.width <= 800 && it.height <= 600 }.maxByOrNull { it.width * it.height } ?: yuvs.minByOrNull { it.width * it.height }!!
    }

    /**
     * 打开摄像头并开始预览；done(打开耗时毫秒) 或 done(-1) 表示失败。done 只会调用一次：
     * 打开过程中被别的客户端抢走（onDisconnected / onError）也会回调 -1，不会让调用方一直等。
     */
    fun open(previewSurface: Surface?, done: (Long) -> Unit) {
        val t0 = Clock.elapsed()
        var answered = false
        val once: (Long) -> Unit = { ms ->
            // 已经被 close() 换掉的旧实例不再回调，避免调用方的循环被重复触发。
            if (!answered && !closed) {
                answered = true
                done(ms)
            }
        }
        preview = previewSurface
        yuv = ImageReader.newInstance(yuvSize.width, yuvSize.height, ImageFormat.YUV_420_888, 3).apply {
            setOnImageAvailableListener({ r -> analyze(r) }, run.worker)
        }
        jpeg = ImageReader.newInstance(jpegSize.width, jpegSize.height, ImageFormat.JPEG, 2)
        try {
            cm.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(d: CameraDevice) {
                    device = d
                    configure { ok -> once(if (ok) Clock.elapsed() - t0 else -1) }
                }

                override fun onDisconnected(d: CameraDevice) {
                    lost(d, "disconnected")
                    once(-1)
                }

                override fun onError(d: CameraDevice, error: Int) {
                    lost(d, "error_$error")
                    once(-1)
                }
            }, run.worker)
        } catch (e: Exception) {
            run.error("camera_open", e)
            lastOpenError = "open_${e.javaClass.simpleName}"
            once(-1)
        }
        // 有的系统在相机被占用时既不回调成功也不回调失败。
        run.worker.postDelayed({ if (!answered) { lastOpenError = "open_timeout"; once(-1) } }, OPEN_TIMEOUT_MS)
    }

    /** 最近一次打开失败的原因，写进记录表的错误列。 */
    @Volatile var lastOpenError: String? = null
        private set

    private fun lost(d: CameraDevice, what: String) {
        isOpen = false
        lastOpenError = what
        if (device === d) {
            device = null
            session = null
        }
        try { d.close() } catch (_: Exception) {}
        onError?.invoke(what)
    }

    private fun configure(done: (Boolean) -> Unit) {
        val d = device ?: return done(false)
        val surfaces = listOfNotNull(yuv?.surface, jpeg?.surface, preview)
        try {
            CameraUtil.createSession(d, surfaces, run.worker, object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(s: CameraCaptureSession) {
                    session = s
                    isOpen = true
                    startRepeating()
                    done(true)
                }

                override fun onConfigureFailed(s: CameraCaptureSession) {
                    run.events.log("camera_configure_failed", id)
                    lastOpenError = "configure_failed"
                    done(false)
                }
            })
        } catch (e: Exception) {
            run.error("camera_configure", e)
            lastOpenError = "configure_${e.javaClass.simpleName}"
            done(false)
        }
    }

    /** 换预览 Surface（界面出现或消失）需要重建会话。 */
    fun setPreview(surface: Surface?, done: (Boolean) -> Unit = {}) {
        if (preview == surface) return done(true)
        preview = surface
        if (device == null) return done(false)
        try { session?.close() } catch (_: Exception) {}
        session = null
        configure(done)
    }

    fun startRepeating() {
        val d = device ?: return
        val s = session ?: return
        val b = d.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW)
        yuv?.surface?.let { b.addTarget(it) }
        preview?.let { b.addTarget(it) }
        applyMode(b, locked)
        try {
            s.setRepeatingRequest(b.build(), object : CameraCaptureSession.CaptureCallback() {
                override fun onCaptureCompleted(session: CameraCaptureSession, request: CaptureRequest, result: TotalCaptureResult) {
                    lastResult = result
                }
            }, run.worker)
        } catch (e: Exception) {
            run.error("camera_repeating", e)
        }
    }

    private fun applyMode(b: CaptureRequest.Builder, lock: LockedParams?) {
        if (lock == null) {
            b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
            b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
            b.set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_ON)
            b.set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_AUTO)
        } else if (lock.manual) {
            b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
            b.set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_OFF)
            lock.exposureNs?.let { b.set(CaptureRequest.SENSOR_EXPOSURE_TIME, it) }
            lock.iso?.let { b.set(CaptureRequest.SENSOR_SENSITIVITY, it) }
            // 关闭自动曝光后数字增益会回到默认值，要和曝光一起锁住，否则锁定后的画面比自动模式暗。
            lock.boost?.let { b.set(CaptureRequest.CONTROL_POST_RAW_SENSITIVITY_BOOST, it) }
            b.set(CaptureRequest.SENSOR_FRAME_DURATION, (lock.exposureNs ?: 33_000_000L).coerceAtLeast(33_333_333L))
            b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_OFF)
            lock.focus?.let { b.set(CaptureRequest.LENS_FOCUS_DISTANCE, it) }
            if (manualPost && lock.gains != null && lock.transform != null) {
                b.set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_OFF)
                b.set(CaptureRequest.COLOR_CORRECTION_MODE, CaptureRequest.COLOR_CORRECTION_MODE_TRANSFORM_MATRIX)
                b.set(CaptureRequest.COLOR_CORRECTION_GAINS, lock.gains)
                b.set(CaptureRequest.COLOR_CORRECTION_TRANSFORM, lock.transform)
            } else {
                b.set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_AUTO)
                b.set(CaptureRequest.CONTROL_AWB_LOCK, true)
            }
        } else {
            // 不支持手动传感器：用 AE/AWB 锁，对焦保持连续（厂商实现不同，报告里注明）。
            b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
            b.set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_ON)
            b.set(CaptureRequest.CONTROL_AE_LOCK, true)
            b.set(CaptureRequest.CONTROL_AWB_MODE, CaptureRequest.CONTROL_AWB_MODE_AUTO)
            b.set(CaptureRequest.CONTROL_AWB_LOCK, true)
            b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
        }
    }

    /** 用当前预览的收敛结果锁定曝光、ISO、对焦、白平衡。 */
    fun lock(): LockedParams {
        val r = lastResult
        val p = LockedParams(
            exposureNs = r?.get(CaptureResult.SENSOR_EXPOSURE_TIME),
            iso = r?.get(CaptureResult.SENSOR_SENSITIVITY),
            boost = r?.get(CaptureResult.CONTROL_POST_RAW_SENSITIVITY_BOOST),
            focus = r?.get(CaptureResult.LENS_FOCUS_DISTANCE),
            gains = r?.get(CaptureResult.COLOR_CORRECTION_GAINS),
            transform = r?.get(CaptureResult.COLOR_CORRECTION_TRANSFORM),
            manual = manualSensor && r?.get(CaptureResult.SENSOR_EXPOSURE_TIME) != null,
        )
        locked = p
        startRepeating()
        return p
    }

    fun unlock() {
        locked = null
        startRepeating()
    }

    class Shot(val jpeg: ByteArray?, val result: TotalCaptureResult?, val latencyMs: Long, val error: String?)

    /** 拍一张 JPEG（质量 95），按当前模式（自动或锁定）。 */
    fun capture(done: (Shot) -> Unit) {
        val d = device
        val s = session
        val jr = jpeg
        if (d == null || s == null || jr == null || !isOpen) return done(Shot(null, null, 0, lastOpenError ?: "not_open"))
        val t0 = Clock.elapsed()
        var result: TotalCaptureResult? = null
        var bytes: ByteArray? = null
        var finished = false
        fun finish(err: String?) {
            if (finished) return
            if (err == null && (result == null || bytes == null)) return
            finished = true
            jr.setOnImageAvailableListener(null, null)
            done(Shot(bytes, result, Clock.elapsed() - t0, err))
        }
        jr.setOnImageAvailableListener({ r ->
            try {
                r.acquireNextImage()?.use { img ->
                    val buf = img.planes[0].buffer
                    bytes = ByteArray(buf.remaining()).also { buf.get(it) }
                }
                finish(null)
            } catch (e: Exception) {
                finish("image_${e.javaClass.simpleName}")
            }
        }, run.worker)
        try {
            val b = d.createCaptureRequest(CameraDevice.TEMPLATE_STILL_CAPTURE)
            b.addTarget(jr.surface)
            yuv?.surface?.let { b.addTarget(it) }
            applyMode(b, locked)
            b.set(CaptureRequest.JPEG_QUALITY, 95.toByte())
            s.capture(b.build(), object : CameraCaptureSession.CaptureCallback() {
                override fun onCaptureCompleted(session: CameraCaptureSession, request: CaptureRequest, r: TotalCaptureResult) {
                    result = r
                    finish(null)
                }

                override fun onCaptureFailed(session: CameraCaptureSession, request: CaptureRequest, failure: android.hardware.camera2.CaptureFailure) {
                    finish("capture_failed_${failure.reason}")
                }
            }, run.worker)
        } catch (e: Exception) {
            // 会话已经被关闭（通常是相机被别的客户端抢走）时 capture 抛 IllegalStateException。
            finish(if (!isOpen && lastOpenError != null) lastOpenError else "capture_exception_${e.javaClass.simpleName}")
        }
        run.worker.postDelayed({ finish("timeout") }, 10_000)
    }

    companion object {
        private const val OPEN_TIMEOUT_MS = 10_000L
    }

    private fun analyze(r: ImageReader) {
        val img = r.acquireLatestImage() ?: return
        img.use {
            val now = Clock.elapsed()
            if (now - lastAnalysis < 200) return
            lastAnalysis = now
            val p = it.planes[0]
            val buf = p.buffer
            val bytes = ByteArray(buf.remaining()).also { a -> buf.get(a) }
            luma = LumaStats.center(bytes, it.width, it.height, p.rowStride, p.pixelStride)
        }
    }

    @Volatile private var closed = false

    fun close() {
        closed = true
        isOpen = false
        try { session?.close() } catch (_: Exception) {}
        session = null
        device?.close()
        device = null
        yuv?.close(); yuv = null
        jpeg?.close(); jpeg = null
    }
}
