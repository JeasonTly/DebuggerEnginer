package com.testengineer.agent

import android.app.Activity
import android.content.Intent
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.net.toUri

/**
 * 桌面入口：只显示版本和当前状态，并提供卸载按钮，方便测完后清理。
 * 不能从这里启动测试，测试只由电脑端通过 adb 控制。跟随系统语言。
 */
class HomeActivity : Activity() {
    private lateinit var status: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val pad = dp(28)
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(pad, dp(72), pad, pad)
        }
        root.addView(ImageView(this).apply {
            setImageResource(R.mipmap.ic_launcher)
            contentDescription = null
        }, LinearLayout.LayoutParams(dp(96), dp(96)))
        root.addView(text(getString(R.string.app_name), 24f, bold = true), wrap(top = 16))
        root.addView(text(getString(R.string.home_version, BuildConfigInfo.versionName(this)), 14f, alpha = 0.7f), wrap(top = 4))
        root.addView(text(getString(R.string.home_desc), 16f), wrap(top = 28))
        status = text("", 16f).apply { setTextColor(getColor(R.color.guide_accent)) }
        root.addView(status, wrap(top = 20))
        root.addView(Button(this).apply {
            text = getString(R.string.home_uninstall)
            setTextColor(getColor(R.color.guide_text))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
            isAllCaps = false
            background = GradientDrawable().apply {
                cornerRadius = dp(10).toFloat()
                setColor(0xFF3A2226.toInt())
                setStroke(dp(1), 0xFFE5484D.toInt())
            }
            setOnClickListener { uninstall() }
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(52)).apply { topMargin = dp(40) })
        setContentView(root)
    }

    override fun onResume() {
        super.onResume()
        val r = AgentService.currentRun()
        status.text = if (r == null) getString(R.string.home_idle)
        else getString(R.string.home_running, AgentService.modulesLabel(this, r.second), r.first)
    }

    private fun uninstall() {
        startActivity(Intent(Intent.ACTION_DELETE, "package:$packageName".toUri()))
    }

    private fun text(s: String, sp: Float, bold: Boolean = false, alpha: Float = 1f) = TextView(this).apply {
        text = s
        setTextSize(TypedValue.COMPLEX_UNIT_SP, sp)
        setTextColor(getColor(R.color.guide_text))
        gravity = Gravity.CENTER_HORIZONTAL
        this.alpha = alpha
        if (bold) typeface = Typeface.DEFAULT_BOLD
        setLineSpacing(0f, 1.25f)
    }

    private fun wrap(top: Int) = LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dp(top) }

    private fun dp(v: Int) = (v * resources.displayMetrics.density + 0.5f).toInt()
}
