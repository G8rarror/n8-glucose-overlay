package com.n8.glucose

/**
 * Sensor-quality checks from the CGM readings alone, as in the Windows overlay (src/Quality.cs). A flag pauses the estimate text
 * and says why; it never hides the reading and never changes the low or high notices. Flagged: readings outside the sensor's
 * 40-400 range, a sudden step of 40 mg/dL or more between neighbouring readings (calibration or sensor error), and the first
 * 30 minutes after a gap of 25 minutes or more (new sensor warm-up or signal loss). On 90 days of history the estimate missed by
 * about 41 mg/dL at flagged moments against 17 elsewhere. A compression-low check was left out: its pattern matched real, treated lows.
 */
object SensorQuality {
    const val SENSOR_MIN = 40
    const val SENSOR_MAX = 400
    /** Readings to look back over: a count, not a time, so the reading before a long gap is still seen. */
    const val READINGS_NEEDED = 12
    const val JUMP_MGDL = 40
    const val GAP_MINUTES = 25.0
    const val HOLD_MINUTES = 30.0

    enum class Kind(val code: String) { NONE("ok"), ABOVE_RANGE("above_range"), BELOW_RANGE("below_range"), JUMP("jump"), RESUMED("resumed") }

    /** size: the signed step (mg/dL) or the gap (minutes). */
    data class Result(val kind: Kind = Kind.NONE, val size: Int = 0) {
        val flagged: Boolean get() = kind != Kind.NONE
        fun text(mmol: Boolean): String? {
            fun f(x: Int) = if (mmol) "%.1f".format(java.util.Locale.ROOT, x / Format.MMOL) else x.toString()
            return when (kind) {
                Kind.ABOVE_RANGE -> "est. paused · above sensor range"
                Kind.BELOW_RANGE -> "est. paused · below sensor range"
                Kind.JUMP -> "est. paused · sudden " + (if (size > 0) "+" else "−") + f(kotlin.math.abs(size)) + " step"
                Kind.RESUMED -> "est. paused · readings resumed after ${size}m gap"
                Kind.NONE -> null
            }
        }
        companion object {
            fun fromCode(code: String?, size: Int): Result = Result(Kind.values().firstOrNull { it.code == code } ?: Kind.NONE, size)
        }
    }

    /** Checks the newest reading against those before it (newest first, deduplicated, any count). */
    fun assess(newestFirst: List<Reading>?): Result {
        if (newestFirst.isNullOrEmpty()) return Result()
        val newest = newestFirst[0]
        if (newest.mgdl > SENSOR_MAX) return Result(Kind.ABOVE_RANGE)
        if (newest.mgdl < SENSOR_MIN) return Result(Kind.BELOW_RANGE)
        for (i in 1 until newestFirst.size) {
            val later = newestFirst[i - 1]; val earlier = newestFirst[i]
            if ((newest.time - later.time) / 60_000.0 > HOLD_MINUTES) break
            val gap = (later.time - earlier.time) / 60_000.0
            if (gap >= GAP_MINUTES) return Result(Kind.RESUMED, Math.round(gap).toInt())
            val step = later.mgdl - earlier.mgdl
            if (gap <= 7.5 && kotlin.math.abs(step) >= JUMP_MGDL && earlier.mgdl in SENSOR_MIN..SENSOR_MAX && later.mgdl <= SENSOR_MAX)
                return Result(Kind.JUMP, step)
        }
        return Result()
    }
}
