package com.testengineer.agent.modules.camera

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.view.View
import com.testengineer.agent.R

/** 相机预览上的取景框（测试卡 A4 比例）和中心十字。 */
class FramingOverlay(context: Context) : View(context) {
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 4f
        color = context.getColor(R.color.guide_accent)
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width.toFloat()
        val h = height.toFloat()
        val fw = w * 0.8f
        val fh = (fw * 210f / 297f).coerceAtMost(h * 0.8f)
        val l = (w - fw) / 2
        val t = (h - fh) / 2
        canvas.drawRect(l, t, l + fw, t + fh, paint)
        val c = w * 0.04f
        canvas.drawLine(w / 2 - c, h / 2, w / 2 + c, h / 2, paint)
        canvas.drawLine(w / 2, h / 2 - c, w / 2, h / 2 + c, paint)
    }
}
