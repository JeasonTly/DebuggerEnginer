package com.testengineer.agent.modules.record

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaMuxer
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import com.testengineer.agent.core.AudioHub
import com.testengineer.agent.core.EventLog
import java.io.File
import java.nio.ByteBuffer
import java.util.ArrayDeque
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * 一段录像：视频编码器的输入 Surface 交给相机，音频从共享采集拷贝 PCM 送 AAC 编码器，两路写进同一个 MP4。
 * MediaRecorder 不能接外部 PCM，所以录音和带声音的录像同时进行时用这个代替。
 *
 * 时间戳：视频帧的时间是相机的 SENSOR_TIMESTAMP；音频块按同一时间轴取（[bootTime] 为 true 时用开机时间，否则用单调时间），
 * 两路都减去第一帧视频的时间。第一帧视频之前的音频丢掉。
 */
class MuxSegment(
    file: File,
    width: Int,
    height: Int,
    fps: Int,
    bitrate: Int,
    hevc: Boolean,
    private val hub: AudioHub,
    audioBitrate: Int,
    private val bootTime: Boolean,
    private val events: EventLog,
) {
    private val thread = HandlerThread("mux-${file.nameWithoutExtension}").apply { start() }
    private val handler = Handler(thread.looper)
    private val muxer = MediaMuxer(file.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
    private val vEnc: MediaCodec
    private val aEnc: MediaCodec
    val surface: Surface

    private var vTrack = -1
    private var aTrack = -1
    private var muxing = false
    private val pending = ArrayList<Triple<Boolean, ByteArray, MediaCodec.BufferInfo>>()
    private var baseUs = -1L
    private var lastAudioUs = -1L
    private var lastVideoUs = -1L

    /** 待编码的 PCM：(采样, 采集时间微秒)。读取线程放，编码线程取。 */
    private val pcm = ArrayDeque<Pair<ShortArray, Long>>()
    private val freeInputs = ArrayDeque<Int>()
    @Volatile private var stopping = false
    private var audioEosQueued = false
    private val outputsDone = CountDownLatch(2)
    var audioSamples = 0L
        private set
    var droppedPcm = 0L
        private set

    private val listener = AudioHub.Listener { buf, n, bootNs, monoNs ->
        if (stopping) return@Listener
        val copy = buf.copyOf(n)
        val us = (if (bootTime) bootNs else monoNs) / 1000
        synchronized(pcm) {
            pcm.addLast(copy to us)
            // 编码器跟不上时最多积压约 2 秒，多出的丢掉并计数。
            while (pcm.size > 100) {
                pcm.removeFirst()
                droppedPcm++
            }
        }
        handler.post { feedAudio() }
    }

    init {
        val mime = if (hevc) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC
        val vf = MediaFormat.createVideoFormat(mime, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
        }
        vEnc = MediaCodec.createEncoderByType(mime)
        vEnc.setCallback(object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {}
            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) = output(codec, index, info, video = true)
            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) = fail("video", e)
            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {
                vTrack = muxer.addTrack(format)
                maybeStart()
            }
        }, handler)
        vEnc.configure(vf, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        surface = vEnc.createInputSurface()

        val af = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_AAC, hub.rate, hub.channels).apply {
            setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
            setInteger(MediaFormat.KEY_BIT_RATE, audioBitrate)
            setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, hub.rate / 50 * hub.channels * 2 * 4)
        }
        aEnc = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC)
        aEnc.setCallback(object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
                freeInputs.addLast(index)
                feedAudio()
            }

            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) = output(codec, index, info, video = false)
            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) = fail("audio", e)
            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {
                aTrack = muxer.addTrack(format)
                maybeStart()
            }
        }, handler)
        aEnc.configure(af, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        vEnc.start()
        aEnc.start()
        hub.add(listener)
    }

    private fun fail(what: String, e: Exception) {
        events.log("mux_${what}_error", "${e.javaClass.simpleName}: ${e.message}")
    }

    /** 在编码线程上：把积压的 PCM 送进空闲的输入缓冲。视频起点没定之前先不送。 */
    private fun feedAudio() {
        if (audioEosQueued) return
        while (freeInputs.isNotEmpty()) {
            val item: Pair<ShortArray, Long>?
            synchronized(pcm) {
                if (baseUs < 0 && !stopping) return
                // 一帧视频都没有就结束了：音频也不要，直接送结束标记。
                if (baseUs < 0) pcm.clear()
                // 第一帧视频之前的音频不要。
                while (pcm.isNotEmpty() && pcm.peekFirst()!!.second < baseUs) pcm.removeFirst()
                item = pcm.pollFirst()
            }
            val index = freeInputs.first
            if (item == null) {
                if (stopping) {
                    freeInputs.removeFirst()
                    aEnc.queueInputBuffer(index, 0, 0, maxOf(lastAudioUs + 1, 0), MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                    audioEosQueued = true
                }
                return
            }
            freeInputs.removeFirst()
            val (samples, captureUs) = item
            val buf: ByteBuffer = aEnc.getInputBuffer(index) ?: continue
            buf.clear()
            val count = minOf(samples.size, buf.remaining() / 2)
            buf.asShortBuffer().put(samples, 0, count)
            var pts = captureUs - baseUs
            if (pts <= lastAudioUs) pts = lastAudioUs + 1
            lastAudioUs = pts
            audioSamples += count / hub.channels
            aEnc.queueInputBuffer(index, 0, count * 2, pts, 0)
        }
    }

    private fun output(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo, video: Boolean) {
        val eos = info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0
        try {
            if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG == 0 && info.size > 0) {
                val out = codec.getOutputBuffer(index)
                if (out != null) {
                    val copy = MediaCodec.BufferInfo()
                    var pts = info.presentationTimeUs
                    if (video) {
                        if (baseUs < 0) {
                            baseUs = pts
                            handler.post { feedAudio() }
                        }
                        pts -= baseUs
                        if (pts <= lastVideoUs) pts = lastVideoUs + 1
                        lastVideoUs = pts
                    }
                    copy.set(0, info.size, pts, info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM.inv())
                    out.position(info.offset)
                    out.limit(info.offset + info.size)
                    if (muxing) {
                        muxer.writeSampleData(if (video) vTrack else aTrack, out, copy)
                    } else {
                        val bytes = ByteArray(info.size)
                        out.get(bytes)
                        pending += Triple(video, bytes, copy)
                    }
                }
            }
        } finally {
            codec.releaseOutputBuffer(index, false)
        }
        if (eos) outputsDone.countDown()
    }

    private fun maybeStart() {
        if (muxing || vTrack < 0 || aTrack < 0) return
        muxer.start()
        muxing = true
        for ((video, bytes, info) in pending) {
            muxer.writeSampleData(if (video) vTrack else aTrack, ByteBuffer.wrap(bytes), info)
        }
        pending.clear()
    }

    /** 结束这一段：两路都送结束标记，等输出写完再关闭文件。返回错误说明，正常时为空。 */
    fun stop(): String {
        hub.remove(listener)
        stopping = true
        var err = ""
        try {
            vEnc.signalEndOfInputStream()
        } catch (e: Exception) {
            err = "video_eos_failed"
        }
        handler.post { feedAudio() }
        if (!outputsDone.await(3, TimeUnit.SECONDS)) err = err.ifEmpty { "eos_timeout" }
        val done = CountDownLatch(1)
        handler.post {
            try { vEnc.stop() } catch (_: Exception) {}
            try { aEnc.stop() } catch (_: Exception) {}
            vEnc.release()
            aEnc.release()
            try {
                if (muxing) muxer.stop() else err = err.ifEmpty { "no_tracks" }
            } catch (e: Exception) {
                err = err.ifEmpty { "muxer_stop_failed" }
            }
            muxer.release()
            surface.release()
            done.countDown()
        }
        done.await(3, TimeUnit.SECONDS)
        thread.quitSafely()
        return err
    }
}
