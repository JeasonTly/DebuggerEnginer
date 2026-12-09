package com.testengineer.agent.guide

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.view.View
import androidx.core.graphics.withSave
import com.testengineer.agent.R
import kotlin.math.min

enum class Illustration { NONE, PHONE_FLAT, FACE, ROTATE, FIGURE8, COVER_EARPIECE, COVER_TOP, VIBRATE, WINDOW, TRIPOD, QUIET }

/** 内置的简单矢量示意图，用 Canvas 画，不需要图片资源。 */
class IllustrationView(context: Context) : View(context) {
    var kind: Illustration = Illustration.NONE
        set(v) { field = v; invalidate() }

    /** FACE：+X -X +Y -Y +Z -Z；ROTATE：X Y Z。 */
    var param: String = ""
        set(v) { field = v; invalidate() }

    /** 0..1，例如旋转进度、遮挡次数。 */
    var progress: Float = 0f
        set(v) { field = v; invalidate() }

    private val rect = RectF()
    private val rect2 = RectF()
    private val path = Path()

    private val stroke = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 6f
        color = context.getColor(R.color.guide_text)
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
    }
    private val accent = Paint(stroke).apply { color = context.getColor(R.color.guide_accent); strokeWidth = 8f }
    private val fill = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL; color = context.getColor(R.color.guide_accent) }
    private val label = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = context.getColor(R.color.guide_text)
        textAlign = Paint.Align.CENTER
        textSize = 42f
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width.toFloat()
        val h = height.toFloat()
        if (w <= 0 || h <= 0) return
        val cx = w / 2
        val cy = h / 2
        val s = min(w, h)
        label.textSize = s / 12
        when (kind) {
            Illustration.NONE -> Unit
            Illustration.PHONE_FLAT, Illustration.QUIET -> {
                flatPhone(canvas, cx, cy, s)
                if (kind == Illustration.QUIET) waves(canvas, cx, cy - s * 0.32f, s * 0.08f)
            }
            Illustration.FACE -> face(canvas, cx, cy, s)
            Illustration.ROTATE -> rotate(canvas, cx, cy, s)
            Illustration.FIGURE8 -> figure8(canvas, cx, cy, s)
            Illustration.COVER_EARPIECE, Illustration.COVER_TOP -> cover(canvas, cx, cy, s)
            Illustration.VIBRATE -> {
                flatPhone(canvas, cx, cy, s)
                for (i in 1..3) {
                    rect.set(cx - s * 0.1f * i - s * 0.2f, cy - s * 0.1f * i - s * 0.12f, cx + s * 0.1f * i + s * 0.2f, cy + s * 0.1f * i + s * 0.12f)
                    canvas.drawArc(rect, -30f, 60f, false, accent)
                }
            }
            Illustration.WINDOW -> window(canvas, cx, cy, s)
            Illustration.TRIPOD -> tripod(canvas, cx, cy, s)
        }
    }

    private fun phone(canvas: Canvas, cx: Float, cy: Float, pw: Float, ph: Float, front: Boolean) {
        val r = rect.apply { set(cx - pw / 2, cy - ph / 2, cx + pw / 2, cy + ph / 2) }
        canvas.drawRoundRect(r, pw * 0.12f, pw * 0.12f, stroke)
        if (front) {
            rect2.set(r.left + pw * 0.08f, r.top + ph * 0.06f, r.right - pw * 0.08f, r.bottom - ph * 0.06f)
            canvas.drawRoundRect(rect2, pw * 0.05f, pw * 0.05f, stroke)
            canvas.drawLine(cx - pw * 0.12f, r.top + ph * 0.03f, cx + pw * 0.12f, r.top + ph * 0.03f, stroke)
        } else {
            canvas.drawCircle(r.left + pw * 0.25f, r.top + pw * 0.25f, pw * 0.1f, stroke)
        }
    }

    private fun flatPhone(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        // 斜视角的平放手机：一个平行四边形加一条桌面线。
        val pw = s * 0.5f
        val ph = s * 0.22f
        val p = path.apply {
            reset()
            moveTo(cx - pw / 2 + ph * 0.6f, cy - ph / 2)
            lineTo(cx + pw / 2 + ph * 0.6f, cy - ph / 2)
            lineTo(cx + pw / 2 - ph * 0.6f, cy + ph / 2)
            lineTo(cx - pw / 2 - ph * 0.6f, cy + ph / 2)
            close()
        }
        canvas.drawPath(p, stroke)
        canvas.drawLine(cx - s * 0.45f, cy + ph / 2 + s * 0.06f, cx + s * 0.45f, cy + ph / 2 + s * 0.06f, accent)
    }

    private fun face(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        val pw = s * 0.3f
        val ph = s * 0.55f
        // 按要朝上的面画手机的样子，再画一个向上的箭头。
        when (param) {
            "+Z" -> flatPhone(canvas, cx, cy + s * 0.1f, s)
            "-Z" -> {
                flatPhone(canvas, cx, cy + s * 0.1f, s)
                canvas.drawText("⇅", cx, cy + s * 0.12f, label)
            }
            "+Y", "-Y" -> {
                canvas.withSave {
                    if (param == "-Y") rotate(180f, cx, cy + s * 0.08f)
                    phone(this, cx, cy + s * 0.08f, pw, ph, true)
                }
            }
            "+X", "-X" -> {
                canvas.withSave {
                    rotate(if (param == "+X") -90f else 90f, cx, cy + s * 0.08f)
                    phone(this, cx, cy + s * 0.08f, pw, ph, true)
                }
            }
        }
        arrowUp(canvas, cx, cy - s * 0.32f, s * 0.14f)
    }

    private fun rotate(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        val pw = s * 0.25f
        val ph = s * 0.45f
        phone(canvas, cx, cy, pw, ph, true)
        val r = s * 0.4f
        when (param) {
            "X" -> canvas.drawLine(cx - r, cy, cx + r, cy, accent)
            "Y" -> canvas.drawLine(cx, cy - r, cx, cy + r, accent)
            else -> canvas.drawCircle(cx, cy, s * 0.02f, fill)
        }
        val oval = rect.apply { set(cx - r, cy - r * 0.35f, cx + r, cy + r * 0.35f) }
        if (param == "Y") oval.set(cx - r * 0.35f, cy - r, cx + r * 0.35f, cy + r)
        if (param == "Z") oval.set(cx - r, cy - r, cx + r, cy + r)
        canvas.drawArc(oval, 0f, 360f * progress.coerceIn(0f, 1f), false, accent)
        canvas.drawText(param, cx + r + s * 0.04f, cy - s * 0.02f, label)
    }

    private fun figure8(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        val r = s * 0.17f
        canvas.drawCircle(cx - r, cy, r, accent)
        canvas.drawCircle(cx + r, cy, r, accent)
        phone(canvas, cx - r * 2 * (progress * 2 - 1), cy - r, s * 0.1f, s * 0.18f, false)
    }

    private fun cover(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        val pw = s * 0.32f
        val ph = s * 0.6f
        phone(canvas, cx, cy + s * 0.05f, pw, ph, true)
        val top = cy + s * 0.05f - ph / 2
        // 手掌：一个半透明的圆角块，在听筒或屏幕顶部上方。
        val palm = rect.apply { set(cx - pw * 0.6f, top - s * 0.12f, cx + pw * 0.6f, top + s * 0.1f) }
        fill.alpha = 110
        canvas.drawRoundRect(palm, s * 0.05f, s * 0.05f, fill)
        fill.alpha = 255
        canvas.drawText("×3", cx + pw, top - s * 0.02f, label)
    }

    private fun window(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        val r = rect2.apply { set(cx - s * 0.35f, cy - s * 0.35f, cx + s * 0.35f, cy + s * 0.2f) }
        canvas.drawRect(r, stroke)
        canvas.drawLine(cx, r.top, cx, r.bottom, stroke)
        canvas.drawLine(r.left, (r.top + r.bottom) / 2, r.right, (r.top + r.bottom) / 2, stroke)
        canvas.drawCircle(r.right - s * 0.08f, r.top + s * 0.08f, s * 0.04f, fill)
        flatPhone(canvas, cx, r.bottom + s * 0.12f, s * 0.6f)
    }

    private fun tripod(canvas: Canvas, cx: Float, cy: Float, s: Float) {
        phone(canvas, cx, cy - s * 0.15f, s * 0.4f, s * 0.22f, false)
        canvas.drawLine(cx, cy - s * 0.04f, cx, cy + s * 0.1f, stroke)
        canvas.drawLine(cx, cy + s * 0.1f, cx - s * 0.2f, cy + s * 0.38f, stroke)
        canvas.drawLine(cx, cy + s * 0.1f, cx + s * 0.2f, cy + s * 0.38f, stroke)
        canvas.drawLine(cx, cy + s * 0.1f, cx, cy + s * 0.38f, stroke)
    }

    private fun arrowUp(canvas: Canvas, x: Float, y: Float, len: Float) {
        canvas.drawLine(x, y + len, x, y - len, accent)
        canvas.drawLine(x, y - len, x - len * 0.4f, y - len * 0.6f, accent)
        canvas.drawLine(x, y - len, x + len * 0.4f, y - len * 0.6f, accent)
    }

    private fun waves(canvas: Canvas, x: Float, y: Float, r: Float) {
        for (i in 1..3) {
            rect.set(x - r * i, y - r * i, x + r * i, y + r * i)
            canvas.drawArc(rect, 200f, 140f, false, accent)
        }
    }
}
