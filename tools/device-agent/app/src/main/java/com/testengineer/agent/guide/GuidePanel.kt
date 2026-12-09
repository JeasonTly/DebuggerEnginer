package com.testengineer.agent.guide

import android.content.Context
import android.graphics.Color
import android.graphics.Typeface
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import com.testengineer.agent.R

/**
 * 引导面板：上面是大字号标题和说明，中间是示意图和实时状态，下面是进度、倒计时和按钮。
 * OVERLAY 模式只在底部显示一行半透明状态，用于 GPU、视频和相机预览。
 */
class GuidePanel(context: Context) : LinearLayout(context) {
    enum class Mode { FULL, OVERLAY, PREVIEW, HIDDEN }

    private val title = text(30f, bold = true)
    private val instruction = text(19f)
    val illustration = IllustrationView(context)
    private val status = text(22f, bold = true)
    private val detail = text(15f)
    private val progress = ProgressBar(context, null, android.R.attr.progressBarStyleHorizontal)
    private val countdown = text(16f)
    private val buttons = LinearLayout(context)
    private val skip = button(R.string.btn_skip)
    private val redo = button(R.string.btn_redo)
    private val next = button(R.string.btn_next)
    private val feedback = GuideFeedback(context)

    var onSkip: (() -> Unit)? = null
    var onRedo: (() -> Unit)? = null
    var onNext: (() -> Unit)? = null

    init {
        orientation = VERTICAL
        val pad = dp(24)
        setPadding(pad, pad * 2, pad, pad)
        addView(title)
        addView(instruction, lp(top = 12))
        addView(illustration, LayoutParams(LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = dp(12); bottomMargin = dp(12) })
        addView(status)
        addView(detail, lp(top = 4))
        addView(progress, lp(top = 16))
        addView(countdown, lp(top = 4))
        buttons.orientation = HORIZONTAL
        buttons.gravity = Gravity.CENTER
        buttons.addView(skip)
        buttons.addView(redo)
        buttons.addView(next)
        addView(buttons, lp(top = 16))
        skip.setOnClickListener { onSkip?.invoke() }
        redo.setOnClickListener { onRedo?.invoke() }
        next.setOnClickListener { onNext?.invoke() }
        progress.max = 1000
        reset()
    }

    fun reset() {
        setMode(Mode.FULL)
        title.text = ""
        instruction.text = ""
        status.text = ""
        detail.text = ""
        countdown.text = ""
        progress.progress = 0
        illustration.kind = Illustration.NONE
        showButtons(skip = false, redo = false, next = false)
        onSkip = null
        onRedo = null
        onNext = null
    }

    fun setMode(mode: Mode) {
        when (mode) {
            Mode.FULL -> {
                visibility = View.VISIBLE
                setBackgroundColor(context.getColor(R.color.guide_bg))
                gravity = Gravity.TOP
                listOf(title, instruction, illustration, progress, buttons).forEach { it.visibility = View.VISIBLE }
            }
            Mode.OVERLAY -> {
                visibility = View.VISIBLE
                setBackgroundColor(Color.TRANSPARENT)
                gravity = Gravity.BOTTOM
                listOf(title, instruction, illustration, progress).forEach { it.visibility = View.GONE }
            }
            Mode.PREVIEW -> {
                // 相机预览：画面在下面，文字加底色，示意图不显示。
                visibility = View.VISIBLE
                setBackgroundColor(Color.TRANSPARENT)
                gravity = Gravity.TOP
                listOf(title, instruction, illustration, progress, buttons).forEach { it.visibility = View.VISIBLE }
                illustration.visibility = View.INVISIBLE
            }
            Mode.HIDDEN -> visibility = View.GONE
        }
        // 画面上叠加文字时加半透明底色，保证在任何画面上都看得清。
        val shade = if (mode == Mode.OVERLAY || mode == Mode.PREVIEW) Color.argb(150, 0, 0, 0) else Color.TRANSPARENT
        listOf(title, instruction, status, detail, countdown).forEach { it.setBackgroundColor(shade) }
    }

    fun setTitle(s: CharSequence) { title.text = s }
    fun setInstruction(s: CharSequence) { instruction.text = s }
    fun setStatus(s: CharSequence) { status.text = s }
    fun setDetail(s: CharSequence) { detail.text = s }
    fun setCountdown(s: CharSequence) { countdown.text = s }

    /** 0..1 */
    fun setProgress(fraction: Double) {
        progress.progress = (fraction.coerceIn(0.0, 1.0) * 1000).toInt()
    }

    fun setStatusOk(ok: Boolean?) {
        status.setTextColor(
            when (ok) {
                true -> context.getColor(R.color.guide_ok)
                false -> context.getColor(R.color.guide_warn)
                null -> context.getColor(R.color.guide_text)
            },
        )
    }

    fun showButtons(skip: Boolean, redo: Boolean, next: Boolean) {
        this.skip.visibility = if (skip) View.VISIBLE else View.GONE
        this.redo.visibility = if (redo) View.VISIBLE else View.GONE
        this.next.visibility = if (next) View.VISIBLE else View.GONE
        buttons.visibility = if (skip || redo || next) View.VISIBLE else View.GONE
    }

    fun setNextLabel(resId: Int) {
        next.setText(resId)
    }

    /** 步骤开始和完成时振动一下并播放提示音。 */
    fun cue(strong: Boolean) = feedback.cue(strong)

    fun speak(text: String, lang: String) = feedback.speak(text, lang)

    fun enableSpeech(enable: Boolean) = feedback.enableSpeech(enable)

    fun release() = feedback.release()

    private fun text(sp: Float, bold: Boolean = false) = TextView(context).apply {
        setTextSize(TypedValue.COMPLEX_UNIT_SP, sp)
        setTextColor(context.getColor(R.color.guide_text))
        if (bold) typeface = Typeface.DEFAULT_BOLD
        setPadding(dp(4), dp(2), dp(4), dp(2))
    }

    private fun button(textRes: Int) = Button(context).apply {
        setText(textRes)
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 18f)
        isAllCaps = false
        layoutParams = LayoutParams(0, LayoutParams.WRAP_CONTENT, 1f).apply { marginStart = dp(6); marginEnd = dp(6) }
    }

    private fun lp(top: Int) = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT).apply { topMargin = dp(top) }

    private fun dp(v: Int) = (v * resources.displayMetrics.density).toInt()
}
