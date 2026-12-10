package com.testengineer.agent.modules.record

import android.annotation.SuppressLint
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioRecord
import android.media.AudioRecordingConfiguration
import android.media.AudioTimestamp
import android.media.AudioTrack
import android.media.MediaRecorder
import android.os.Build
import com.testengineer.agent.GuideHost
import com.testengineer.agent.R
import com.testengineer.agent.core.AgentRun
import com.testengineer.agent.core.Clock
import com.testengineer.agent.core.CsvLog
import com.testengineer.agent.core.Dsp
import com.testengineer.agent.core.EndReason
import com.testengineer.agent.core.Fmt
import com.testengineer.agent.core.Protocol
import com.testengineer.agent.core.RunStatus
import com.testengineer.agent.core.Stats
import com.testengineer.agent.core.WavWriter
import com.testengineer.agent.guide.Face
import com.testengineer.agent.guide.GuideDriver
import com.testengineer.agent.guide.GuideStep
import com.testengineer.agent.guide.Illustration
import com.testengineer.agent.guide.StepOutcome
import com.testengineer.agent.guide.StepRecord
import com.testengineer.agent.guide.StepSpec
import com.testengineer.agent.guide.StillnessDetector
import com.testengineer.agent.modules.AgentModule
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.sqrt

/**
 * 录音。mode=long：AudioRecord 持续读取，每秒算 RMS、峰值、削波、读到的帧数，记录静音段、断档、被打断；
 * mode=loopback（引导式）：录底噪，再扬声器播放 1 kHz + 扫频并同时录音，算往返延迟、1 kHz 电平、频段相对电平，重复 3 次。
 * plan：source=mic|camcorder|voice_recognition|unprocessed，rate（默认 48000），channels（1|2），
 * save（保存 WAV），segment_s（60），keep（10），silence_db（30），silence_ms（2000）。
 */
@SuppressLint("MissingPermission")
class RecordModule(run: AgentRun) : AgentModule(run) {
    private val mode = run.plan.str("mode", "long")
    override val needsUi: Boolean get() = mode == "loopback"

    private val rate = run.plan.int("rate", 48000)
    private val channels = if (mode == "loopback") 1 else run.plan.int("channels", 1).coerceIn(1, 2)
    private val sourceName = run.plan.str("source", if (mode == "loopback") "unprocessed" else "mic")
    private val am = run.context.getSystemService(AudioManager::class.java)

    private var record: AudioRecord? = null
    /** shared=true 时（同一轮还有带声音的录像）不自己开 AudioRecord，而是订阅共享采集。 */
    private val shared = mode == "long" && run.plan.bool("shared", false)
    private var hub: com.testengineer.agent.core.AudioHub? = null
    private val hubListener = com.testengineer.agent.core.AudioHub.Listener { buf, n, _, _ -> process(buf, n) }
    private var reader: Thread? = null
    @Volatile private var reading = false
    private lateinit var load: CsvLog

    // 每秒累计（读线程写，tick 读）
    private val lock = Object()
    private var secSumSq = 0.0
    private var secSamples = 0L
    private var secPeak = 0
    private var secClipped = 0L
    private var secFrames = 0L
    private var readErrors = 0

    // 汇总
    private var totalFrames = 0L
    private val rmsFirst10 = ArrayList<Double>()
    private var baseline = Double.NaN
    private var silentSince = 0L
    private var inSilence = false
    private var silenceCount = 0
    private var silenceTotalMs = 0L
    private var gapCount = 0
    private var clippedTotal = 0L
    private var interruptions = 0
    @Volatile private var silenced = false
    private var lastTickAt = 0L
    private var lastTs: AudioTimestamp? = null
    private val rmsHistory = ArrayList<Double>()

    // WAV 分段
    private val save = run.plan.bool("save", false)
    private val segmentFrames = run.plan.long("segment_s", 60) * rate
    private val keep = run.plan.int("keep", 10)
    private var wav: WavWriter? = null
    private var wavFrames = 0L
    private var wavIndex = 0

    // 回环
    private var driver: GuideDriver? = null
    private var host: GuideHost? = null
    @Volatile private var capturing = false
    private var capture = ShortArray(0)
    private var captureLen = 0
    /** 读取线程累计读到的帧数（回环为单声道），用来把采集缓冲映射到 AudioRecord 时间戳。 */
    private var readerFrames = 0L
    private var captureStartFrame = -1L
    /** 刺激第 0 帧到达 DAC 的 CLOCK_MONOTONIC 时刻（ns），拿不到为 -1。 */
    @Volatile private var playStartNs = -1L
    private val loopResults = ArrayList<Map<String, Any?>>()
    private var noiseDbfs = Double.NaN
    /** 回环期间临时调整媒体音量，stop() 时恢复；-1 表示未改动。 */
    private var origMusicVol = -1
    private var testMusicVol = -1
    private val minSnrDb = run.plan.double("min_snr_db", 10.0)
    private var sm: SensorManager? = null
    private val accel = DoubleArray(3)
    private val still = StillnessDetector()
    private val sensorListener = object : SensorEventListener {
        override fun onSensorChanged(e: SensorEvent) {
            val now = Clock.elapsed()
            if (e.sensor.type == Sensor.TYPE_ACCELEROMETER) {
                accel[0] = e.values[0].toDouble(); accel[1] = e.values[1].toDouble(); accel[2] = e.values[2].toDouble()
                still.addAccel(now, accel[0], accel[1], accel[2])
            } else {
                still.addGyro(now, e.values[0].toDouble(), e.values[1].toDouble(), e.values[2].toDouble())
            }
        }

        override fun onAccuracyChanged(sensor: Sensor, accuracy: Int) {}
    }

    private val recCallback = object : AudioManager.AudioRecordingCallback() {
        override fun onRecordingConfigChanged(configs: MutableList<AudioRecordingConfiguration>) {
            val session = record?.audioSessionId ?: return
            val mine = configs.firstOrNull { it.clientAudioSessionId == session }
            val nowSilenced = when {
                mine == null -> true
                Build.VERSION.SDK_INT >= 29 -> mine.isClientSilenced
                else -> false
            }
            if (nowSilenced != silenced) {
                silenced = nowSilenced
                if (nowSilenced) interruptions++
                run.events.log(if (nowSilenced) "record_silenced" else "record_resumed", if (mine == null) "config_missing" else "")
            }
            val others = configs.count { it.clientAudioSessionId != session }
            if (others > 0) run.events.log("record_other_clients", others.toString())
        }
    }

    override fun start() {
        load = CsvLog(run.files, Protocol.LOAD_FILE, listOf("elapsed_ms", "rms_dbfs", "peak_dbfs", "clipped", "frames", "expected_frames", "silenced", "in_silence"))
        openRecord()
        am.registerAudioRecordingCallback(recCallback, run.worker)
        if (mode == "loopback") startLoopback() else run.status = RunStatus.RUNNING
        run.phase = mode
    }

    private fun audioSource(): Int = when (sourceName) {
        "camcorder" -> MediaRecorder.AudioSource.CAMCORDER
        "voice_recognition" -> MediaRecorder.AudioSource.VOICE_RECOGNITION
        "unprocessed" -> if (am.getProperty(AudioManager.PROPERTY_SUPPORT_AUDIO_SOURCE_UNPROCESSED) == "true") MediaRecorder.AudioSource.UNPROCESSED else {
            run.events.log("record_unprocessed_unsupported", "")
            MediaRecorder.AudioSource.VOICE_RECOGNITION
        }
        else -> MediaRecorder.AudioSource.MIC
    }

    private fun openRecord() {
        if (shared) {
            val h = com.testengineer.agent.core.AudioHub.acquire(run.runId, audioSource(), rate, channels, run.events)
            hub = h
            record = h.record
            h.add(hubListener)
            run.events.log("record_start", "source=$sourceName rate=${h.rate} ch=${h.channels} shared=true session=${h.record.audioSessionId}")
            return
        }
        val chMask = if (channels == 2) AudioFormat.CHANNEL_IN_STEREO else AudioFormat.CHANNEL_IN_MONO
        val minBuf = AudioRecord.getMinBufferSize(rate, chMask, AudioFormat.ENCODING_PCM_16BIT)
        val r = AudioRecord.Builder()
            .setAudioSource(audioSource())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(chMask).build())
            .setBufferSizeInBytes(max(minBuf * 4, rate * channels * 2 / 5))
            .build()
        if (r.state != AudioRecord.STATE_INITIALIZED) throw IllegalStateException("AudioRecord not initialized")
        record = r
        r.startRecording()
        run.events.log("record_start", "source=$sourceName rate=$rate ch=$channels session=${r.audioSessionId}")
        reading = true
        reader = Thread({ readLoop(r) }, "record-reader").apply { start() }
    }

    private fun readLoop(r: AudioRecord) {
        val chunk = rate / 50 * channels
        val buf = ShortArray(chunk)
        while (reading) {
            val n = r.read(buf, 0, buf.size)
            if (n < 0) {
                synchronized(lock) { readErrors++ }
                run.events.log("record_read_error", n.toString())
                Thread.sleep(100)
                continue
            }
            if (n == 0) continue
            process(buf, n)
        }
    }

    /** 处理读到的一块（自己读取或共享采集分发，都在读取线程上）。 */
    private fun process(buf: ShortArray, n: Int) {
        kotlin.run {
            var sumSq = 0.0
            var peak = 0
            var clipped = 0L
            for (i in 0 until n) {
                val v = buf[i].toInt()
                sumSq += v.toDouble() * v
                val a = abs(v)
                if (a > peak) peak = a
                if (a >= 32767) clipped++
            }
            synchronized(lock) {
                secSumSq += sumSq; secSamples += n; if (peak > secPeak) secPeak = peak; secClipped += clipped; secFrames += n / channels
            }
            if (capturing) synchronized(lock) {
                if (captureLen == 0) captureStartFrame = readerFrames
                if (captureLen + n > capture.size) capture = capture.copyOf(max(capture.size * 2, captureLen + n))
                System.arraycopy(buf, 0, capture, captureLen, n)
                captureLen += n
            }
            synchronized(lock) { readerFrames += n / channels }
            if (save) writeWav(buf, n)
        }
    }

    private fun writeWav(buf: ShortArray, n: Int) {
        if (wav == null || wavFrames >= segmentFrames) {
            wav?.close()
            wavIndex++
            run.files.keepLatest("rec", "audio-", keep - 1)
            wav = WavWriter(run.files.file("rec/audio-%05d.wav".format(wavIndex)), rate, channels)
            wavFrames = 0
        }
        wav?.write(buf, n)
        wavFrames += n / channels
    }

    override fun tick(nowElapsed: Long) {
        val dt = if (lastTickAt > 0) nowElapsed - lastTickAt else 1000L
        lastTickAt = nowElapsed
        val sumSq: Double; val samples: Long; val peak: Int; val clipped: Long; val frames: Long
        synchronized(lock) {
            sumSq = secSumSq; samples = secSamples; peak = secPeak; clipped = secClipped; frames = secFrames
            secSumSq = 0.0; secSamples = 0; secPeak = 0; secClipped = 0; secFrames = 0
        }
        val rmsDb = if (samples > 0) Dsp.toDb(sqrt(sumSq / samples) / 32768.0) else Dsp.FLOOR_DB
        val peakDb = Dsp.toDb(peak / 32768.0)
        val expected = rate * dt / 1000
        totalFrames += frames
        clippedTotal += clipped
        rmsHistory += rmsDb
        // 断档：这一秒读到的帧数明显少于应有帧数，或者 AudioRecord 的时间戳出现跳变。
        if (frames < expected * 0.9 && nowElapsed - run.startedElapsedMs > 3000) {
            gapCount++
            run.events.log("record_gap", "frames=$frames expected=$expected")
        }
        checkTimestamp()
        // 静音段：基线取开始后前 10 秒 RMS 的中位数。
        if (baseline.isNaN()) {
            rmsFirst10 += rmsDb
            if (rmsFirst10.size >= 10) baseline = Stats.median(rmsFirst10)
        } else if (mode == "long") {
            val thr = baseline - run.plan.double("silence_db", 30.0)
            if (rmsDb < thr) {
                if (silentSince == 0L) silentSince = nowElapsed
                if (!inSilence && nowElapsed - silentSince >= run.plan.long("silence_ms", 2000)) {
                    inSilence = true
                    silenceCount++
                    run.events.log("record_silence_start", "rms=${rmsDb.toInt()} baseline=${baseline.toInt()}")
                }
            } else {
                if (inSilence) {
                    silenceTotalMs += nowElapsed - silentSince
                    run.events.log("record_silence_end", "ms=${nowElapsed - silentSince}")
                }
                inSilence = false
                silentSince = 0
            }
        }
        load.row(listOf(nowElapsed, rmsDb, peakDb, clipped, frames, expected, silenced, inSilence))
        load.flush()
        run.setCounter("rms_dbfs", rmsDb)
        run.setCounter("gaps", gapCount)
        run.setCounter("silences", silenceCount)
        run.setCounter("interruptions", interruptions)
    }

    private fun checkTimestamp() {
        val r = record ?: return
        val ts = AudioTimestamp()
        if (r.getTimestamp(ts, AudioTimestamp.TIMEBASE_BOOTTIME) != AudioRecord.SUCCESS) return
        val prev = lastTs
        lastTs = ts
        if (prev == null) return
        val dFramesMs = (ts.framePosition - prev.framePosition) * 1000.0 / rate
        val dTimeMs = (ts.nanoTime - prev.nanoTime) / 1e6
        if (dTimeMs - dFramesMs > 100) {
            gapCount++
            run.events.log("record_timestamp_jump", "time_ms=${dTimeMs.toInt()} frames_ms=${dFramesMs.toInt()}")
        }
    }

    // ---------------- 回环（引导式） ----------------

    private fun startLoopback() {
        setLoopVolume()
        sm = run.context.getSystemService(SensorManager::class.java)
        sm?.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)?.let { sm?.registerListener(sensorListener, it, SensorManager.SENSOR_DELAY_GAME, run.worker) }
        sm?.getDefaultSensor(Sensor.TYPE_GYROSCOPE)?.let { sm?.registerListener(sensorListener, it, SensorManager.SENSOR_DELAY_GAME, run.worker) }
        val steps = ArrayList<GuideStep>()
        steps += GuideStep(
            StepSpec("record.loop.place", holdMs = 3000, timeoutMs = 120_000, measureMs = 0),
            R.string.loop_place_title, R.string.loop_place_instr, Illustration.QUIET,
            satisfied = { now -> musicVol() > 0 && Face.of(accel[0], accel[1], accel[2]) == Face.POS_Z && still.isStill(now) },
            status = { now ->
                run.str(when {
                    // 部分机型（如 vivo）不允许程序修改媒体音量，只能请用户按音量键。
                    musicVol() == 0 -> R.string.loop_volume_zero
                    Face.of(accel[0], accel[1], accel[2]) == Face.POS_Z && still.isStill(now) -> R.string.loop_ready
                    else -> R.string.loop_not_flat
                })
            },
        )
        steps += GuideStep(
            StepSpec("record.loop.noise", holdMs = 0, timeoutMs = 0, measureMs = 3000),
            R.string.loop_noise_title, R.string.loop_noise_instr, Illustration.QUIET,
            status = { run.str(R.string.loop_recording) },
            onMeasureStart = { beginCapture() },
            onEnd = { rec ->
                val x = endCapture()
                noiseDbfs = Dsp.toDb(Dsp.rms(x))
                rec.measurements["noise_dbfs"] = noiseDbfs
            },
        )
        val stimulus = buildStimulus()
        for (i in 1..3) {
            steps += GuideStep(
                StepSpec("record.loop.rep$i", holdMs = 0, timeoutMs = 0, measureMs = (stimulus.size * 1000L / rate) + 1200),
                R.string.loop_rep_title, R.string.loop_rep_instr, Illustration.QUIET,
                status = { run.str(R.string.loop_playing, i) },
                onMeasureStart = {
                    beginCapture()
                    playStimulus(stimulus)
                },
                onEnd = { rec ->
                    val x = endCapture()
                    saveLoopWav(i, x)
                    val m = analyzeLoop(x, stimulus)
                    m["music_volume"] = musicVol()
                    rec.measurements.putAll(m)
                    loopResults += m
                    if (i == 3) rec.measurements["consistency"] = consistency()
                },
            )
        }
        driver = GuideDriver(run, steps) { records -> onLoopDone(records) }.also { it.start() }
    }

    private fun onLoopDone(records: List<StepRecord>) {
        run.events.log("loopback_done", records.joinToString(" ") { "${it.id}=${it.outcome.wire}" })
        val h = host
        if (h != null) run.main.post { h.panel.setTitle(run.str(R.string.guide_all_done)); h.panel.setStatus(""); h.panel.showButtons(skip = false, redo = true, next = false) }
        if (records.none { it.outcome == StepOutcome.COMPLETED && it.id.startsWith("record.loop.rep") }) run.events.log("loopback_no_data", "")
        run.requestFinish(EndReason.DONE)
    }

    private val stimToneS = 1.0
    private val stimGapS = 0.25
    private val stimSweepS = 2.0
    private val sweepF0 = 100.0
    private val sweepF1 = 12000.0

    /** 刺激信号：1 kHz 正弦 1 秒 + 0.25 秒静音 + 对数扫频 100 Hz–12 kHz 2 秒，前后各留 0.1 秒渐入渐出。 */
    private fun buildStimulus(): DoubleArray {
        val tone = Dsp.sine(rate, 1000.0, stimToneS, 0.5)
        val gap = DoubleArray((rate * stimGapS).toInt())
        val sweep = Dsp.logSweep(rate, sweepF0, sweepF1, stimSweepS, 0.5)
        val all = tone + gap + sweep
        val fade = rate / 100
        for (i in 0 until fade) {
            val g = i.toDouble() / fade
            all[i] *= g
            all[tone.size - 1 - i] *= g
            all[tone.size + gap.size + i] *= g
            all[all.size - 1 - i] *= g
        }
        return all
    }

    private fun setLoopVolume() {
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
        val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC)
        val want = (max * run.plan.int("volume_pct", 60).coerceIn(1, 100) + 50) / 100
        testMusicVol = cur
        if (cur == want) { run.events.log("loopback_volume", "unchanged=$cur max=$max"); return }
        try {
            am.setStreamVolume(AudioManager.STREAM_MUSIC, want, 0)
            origMusicVol = cur
            testMusicVol = am.getStreamVolume(AudioManager.STREAM_MUSIC)
            run.events.log("loopback_volume", "from=$cur to=$testMusicVol max=$max")
        } catch (e: SecurityException) {
            run.events.log("loopback_volume_failed", "cur=$cur max=$max ${e.javaClass.simpleName}")
        }
    }

    private fun restoreVolume() {
        if (origMusicVol < 0) return
        try {
            am.setStreamVolume(AudioManager.STREAM_MUSIC, origMusicVol, 0)
            run.events.log("loopback_volume_restored", "to=$origMusicVol")
        } catch (e: SecurityException) {
            run.events.log("loopback_volume_restore_failed", e.javaClass.simpleName)
        }
        origMusicVol = -1
    }

    private fun playStimulus(stim: DoubleArray) {
        val pcm = ShortArray(stim.size) { (stim[it] * 32767).toInt().toShort() }
        val t = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(AudioFormat.CHANNEL_OUT_MONO).build())
            .setBufferSizeInBytes(pcm.size * 2)
            .setTransferMode(AudioTrack.MODE_STATIC)
            .build()
        t.write(pcm, 0, pcm.size)
        playStartNs = -1L
        t.play()
        pollPlayTimestamp(t, 0)
        run.worker.postDelayed({ t.release() }, pcm.size * 1000L / rate + 1500)
    }

    /** AudioTrack 时间戳要播放一会儿才有效，每 50 ms 查一次，最多 1.5 秒。 */
    private fun pollPlayTimestamp(t: AudioTrack, tries: Int) {
        run.worker.postDelayed({
            val ts = AudioTimestamp()
            val ok = try { t.getTimestamp(ts) } catch (_: IllegalStateException) { false }
            if (ok && ts.framePosition > 0) playStartNs = ts.nanoTime - ts.framePosition * 1_000_000_000L / rate
            else if (tries < 30) pollPlayTimestamp(t, tries + 1)
        }, 50)
    }

    /** 采集缓冲第 k 帧被 ADC 采到的 CLOCK_MONOTONIC 时刻（ns），拿不到为 -1。 */
    private fun captureFrameNs(k: Int): Long {
        val r = record ?: return -1
        if (captureStartFrame < 0) return -1
        val ts = AudioTimestamp()
        if (r.getTimestamp(ts, AudioTimestamp.TIMEBASE_MONOTONIC) != AudioRecord.SUCCESS) return -1
        return ts.nanoTime + (captureStartFrame + k - ts.framePosition) * 1_000_000_000L / rate
    }

    private fun beginCapture() {
        synchronized(lock) {
            capture = ShortArray(rate * 6)
            captureLen = 0
            captureStartFrame = -1L
        }
        capturing = true
    }

    private fun endCapture(): DoubleArray {
        capturing = false
        synchronized(lock) { return Dsp.shortsToDoubles(capture, captureLen) }
    }

    private fun saveLoopWav(i: Int, x: DoubleArray) {
        val w = WavWriter(run.files.file("rec/loopback-$i.wav"), rate, 1)
        val s = ShortArray(x.size) { (x[it] * 32767).toInt().coerceIn(-32768, 32767).toShort() }
        w.write(s, s.size)
        w.close()
    }

    private fun musicVol() = am.getStreamVolume(AudioManager.STREAM_MUSIC)

    private fun analyzeLoop(x: DoubleArray, stim: DoubleArray): MutableMap<String, Any?> {
        val maxLag = (rate * 0.6).toInt()
        val (lag, corr) = Dsp.delayByXcorr(x, stim, maxLag)
        val toneFrom = lag + (rate * 0.1).toInt()
        val toneTo = lag + (rate * (stimToneS - 0.1)).toInt()
        val level1k = Dsp.toDb(Dsp.goertzelAmplitude(x, rate, 1000.0, toneFrom, toneTo))
        val sweepStart = lag + ((stimToneS + stimGapS) * rate).toInt()
        val bands = linkedMapOf<String, Any?>()
        var ref = Double.NaN
        val bandLevels = LinkedHashMap<Int, Double>()
        for (f in listOf(125, 250, 500, 1000, 2000, 4000, 8000)) {
            val t0 = Dsp.sweepTimeOf(f / 1.122, sweepF0, sweepF1, stimSweepS) // ±1/6 倍频程
            val t1 = Dsp.sweepTimeOf(f * 1.122, sweepF0, sweepF1, stimSweepS)
            val lv = Dsp.toDb(Dsp.rms(x, sweepStart + (t0 * rate).toInt(), sweepStart + (t1 * rate).toInt()))
            bandLevels[f] = lv
            if (f == 1000) ref = lv
        }
        for ((f, lv) in bandLevels) bands["${f}hz_rel_db"] = lv - ref
        val snr = if (noiseDbfs.isNaN()) Double.NaN else level1k - noiseDbfs
        testMusicVol = musicVol()
        // 规则：1 kHz 段高出底噪不足 min_snr_db 视为未检测到回放信号，延迟与频段数据不可用。
        val detected = !snr.isNaN() && snr >= minSnrDb
        val appLag = lag * 1000.0 / rate
        val capNs = captureFrameNs(lag)
        val playNs = playStartNs
        // 时间戳对齐后的声学路径延迟（DAC 输出 → ADC 采到）；拿不到时间戳时为空，只留应用层时延。
        val latency: Double? = if (capNs > 0 && playNs > 0) (capNs - playNs) / 1e6 else null
        if (!detected) run.events.log("loopback_no_signal", "snr_db=${Fmt.num(snr, 1)} level_1k_dbfs=${Fmt.num(level1k, 1)}")
        return linkedMapOf(
            "signal_detected" to detected,
            "latency_ms" to if (detected) latency else null,
            "app_lag_ms" to appLag,
            "xcorr_peak" to corr,
            "level_1k_dbfs" to level1k,
            "snr_1k_db" to if (snr.isNaN()) null else snr,
            "bands" to if (detected) bands else null,
        )
    }

    private fun consistency(): Map<String, Any?> {
        val ok = loopResults.filter { it["signal_detected"] == true }
        val lat = ok.mapNotNull { (it["latency_ms"] as? Double) }
        val lv = ok.mapNotNull { (it["level_1k_dbfs"] as? Double) }
        return linkedMapOf(
            "latency_spread_ms" to if (lat.size >= 2) lat.max() - lat.min() else null,
            "level_spread_db" to if (lv.size >= 2) lv.max() - lv.min() else null,
            "reps" to loopResults.size,
            "reps_with_signal" to ok.size,
        )
    }

    override fun onCommand(cmd: String) {
        if (driver?.command(cmd) != true) super.onCommand(cmd)
    }

    override fun attachUi(host: GuideHost) {
        this.host = host
        driver?.attach(host)
    }

    override fun detachUi() {
        driver?.detach()
        host = null
    }

    override fun stop() {
        driver?.stop()
        restoreVolume()
        sm?.unregisterListener(sensorListener)
        am.unregisterAudioRecordingCallback(recCallback)
        reading = false
        reader?.join(1500)
        val h = hub
        if (h != null) {
            h.remove(hubListener)
            com.testengineer.agent.core.AudioHub.release(h)
            hub = null
            record = null
        }
        record?.let {
            try { it.stop() } catch (_: IllegalStateException) {}
            it.release()
        }
        wav?.close()
        wav = null
        if (inSilence && silentSince > 0) silenceTotalMs += Clock.elapsed() - silentSince
    }

    override fun result(): JSONObject {
        val o = JSONObject().put("mode", mode).put("source", sourceName).put("rate", rate).put("channels", channels).put("sharedCapture", shared)
        o.put("frames", totalFrames).put("gaps", gapCount).put("clipped", clippedTotal).put("readErrors", readErrors)
        o.put("silences", silenceCount).put("silenceTotalMs", silenceTotalMs).put("interruptions", interruptions)
        o.put("baselineDbfs", if (baseline.isNaN()) JSONObject.NULL else baseline)
        o.put("rmsMedianDbfs", Stats.median(rmsHistory).let { if (it.isNaN()) JSONObject.NULL else it })
        if (mode == "loopback") {
            o.put("noiseDbfs", if (noiseDbfs.isNaN()) JSONObject.NULL else noiseDbfs)
            o.put("musicVolume", testMusicVol).put("musicVolumeMax", am.getStreamMaxVolume(AudioManager.STREAM_MUSIC))
            o.put("reps", JSONArray(loopResults.map { com.testengineer.agent.core.Json.wrap(it) }))
            o.put("consistency", com.testengineer.agent.core.Json.wrap(consistency()))
        }
        return o
    }
}
