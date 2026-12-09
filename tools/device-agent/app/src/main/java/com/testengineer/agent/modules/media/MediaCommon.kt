package com.testengineer.agent.modules.media

import android.media.MediaCodecList
import android.net.Uri
import android.os.Build
import androidx.core.net.toUri
import java.io.File

object MediaCommon {
    /** 路径或 content:// / file:// 地址 → Uri。 */
    fun uriOf(path: String): Uri = if (path.startsWith("content://") || path.startsWith("file://") || path.startsWith("http")) path.toUri() else Uri.fromFile(File(path))

    /** 解码器是否硬件解码：API 29+ 直接问系统，旧系统按名字判断。 */
    fun isHardware(codecName: String): Boolean? {
        if (Build.VERSION.SDK_INT >= 29) {
            val info = MediaCodecList(MediaCodecList.ALL_CODECS).codecInfos.firstOrNull { it.name == codecName } ?: return null
            return info.isHardwareAccelerated
        }
        val n = codecName.lowercase()
        return !(n.startsWith("omx.google.") || n.startsWith("c2.android.") || n.contains(".sw."))
    }
}
