package com.testengineer.agent.modules.camera

/** 亮度平面（Y）的简单统计，用于摆位时实时提示：中心区域平均亮度和拉普拉斯方差（清晰度）。 */
object LumaStats {
    data class Result(val mean: Double, val sharpness: Double)

    /**
     * y：Y 平面字节，rowStride：每行字节数，pixelStride：相邻像素间隔。
     * 只算中心 1/3 区域，每隔 step 个像素取一个点，保证每帧耗时很小。
     */
    fun center(y: ByteArray, width: Int, height: Int, rowStride: Int, pixelStride: Int = 1, step: Int = 2): Result {
        val x0 = width / 3
        val x1 = width * 2 / 3
        val y0 = height / 3
        val y1 = height * 2 / 3
        fun px(x: Int, r: Int) = y[r * rowStride + x * pixelStride].toInt() and 0xff
        var sum = 0.0
        var n = 0
        var lapSum = 0.0
        var lapSq = 0.0
        var ln = 0
        var r = y0 + step
        while (r < y1 - step) {
            var x = x0 + step
            while (x < x1 - step) {
                val c = px(x, r)
                sum += c
                n++
                val lap = (px(x - step, r) + px(x + step, r) + px(x, r - step) + px(x, r + step) - 4 * c).toDouble()
                lapSum += lap
                lapSq += lap * lap
                ln++
                x += step
            }
            r += step
        }
        val mean = if (n > 0) sum / n else 0.0
        val lapMean = if (ln > 0) lapSum / ln else 0.0
        val variance = if (ln > 1) lapSq / ln - lapMean * lapMean else 0.0
        return Result(mean, variance)
    }
}
