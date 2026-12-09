package com.testengineer.agent

import android.content.Context
import android.content.pm.PackageManager
import android.os.Build

/** 从包信息读版本，不依赖 BuildConfig 生成。 */
object BuildConfigInfo {
    private fun info(ctx: Context) = try {
        if (Build.VERSION.SDK_INT >= 33) {
            ctx.packageManager.getPackageInfo(ctx.packageName, PackageManager.PackageInfoFlags.of(0))
        } else {
            @Suppress("DEPRECATION")
            ctx.packageManager.getPackageInfo(ctx.packageName, 0)
        }
    } catch (_: PackageManager.NameNotFoundException) {
        null
    }

    fun versionName(ctx: Context): String = info(ctx)?.versionName ?: "?"

    fun versionCode(ctx: Context): Long = info(ctx)?.let { if (Build.VERSION.SDK_INT >= 28) it.longVersionCode else @Suppress("DEPRECATION") it.versionCode.toLong() } ?: 0L
}
