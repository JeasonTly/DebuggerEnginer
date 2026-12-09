package com.testengineer.agent.guide

import android.content.Context
import android.media.AudioManager
import android.media.ToneGenerator
import android.os.Build
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.speech.tts.TextToSpeech
import java.util.Locale

/** 振动、提示音、可选的语音播报，让用户不用一直盯着屏幕。 */
class GuideFeedback(private val context: Context) {
    private var tone: ToneGenerator? = try {
        ToneGenerator(AudioManager.STREAM_MUSIC, 70)
    } catch (_: RuntimeException) {
        null
    }
    private var tts: TextToSpeech? = null
    private var ttsReady = false

    fun cue(strong: Boolean) {
        vibrator()?.vibrate(VibrationEffect.createOneShot(if (strong) 250 else 80, VibrationEffect.DEFAULT_AMPLITUDE))
        tone?.startTone(if (strong) ToneGenerator.TONE_PROP_ACK else ToneGenerator.TONE_PROP_BEEP, if (strong) 300 else 120)
    }

    fun enableSpeech(enable: Boolean) {
        if (enable && tts == null) {
            tts = TextToSpeech(context.applicationContext) { status -> ttsReady = status == TextToSpeech.SUCCESS }
        } else if (!enable) {
            tts?.shutdown()
            tts = null
            ttsReady = false
        }
    }

    fun speak(text: String, lang: String) {
        val t = tts ?: return
        if (!ttsReady) return
        t.language = if (lang == "zh") Locale.SIMPLIFIED_CHINESE else Locale.ENGLISH
        t.speak(text, TextToSpeech.QUEUE_FLUSH, null, "guide")
    }

    fun release() {
        tone?.release()
        tone = null
        enableSpeech(false)
    }

    private fun vibrator(): Vibrator? = if (Build.VERSION.SDK_INT >= 31) {
        context.getSystemService(VibratorManager::class.java)?.defaultVibrator
    } else {
        @Suppress("DEPRECATION")
        context.getSystemService(Vibrator::class.java)
    }
}
