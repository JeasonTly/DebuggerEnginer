package com.testengineer.agent.core

import android.content.Context
import android.content.res.Configuration
import androidx.core.content.edit
import java.util.Locale

/** APK 的界面语言跟随 TestEngineer：lang = zh | en。 */
object L10n {
    private const val PREFS = "agent"
    private const val KEY_LANG = "lang"

    fun normalize(lang: String?): String = if (lang != null && lang.lowercase(Locale.ROOT).startsWith("zh")) "zh" else "en"

    fun save(ctx: Context, lang: String) {
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit { putString(KEY_LANG, normalize(lang)) }
    }

    fun saved(ctx: Context): String = normalize(ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(KEY_LANG, "en"))

    fun wrap(base: Context, lang: String): Context {
        val locale = if (normalize(lang) == "zh") Locale.SIMPLIFIED_CHINESE else Locale.ENGLISH
        val config = Configuration(base.resources.configuration)
        config.setLocale(locale)
        return base.createConfigurationContext(config)
    }
}
