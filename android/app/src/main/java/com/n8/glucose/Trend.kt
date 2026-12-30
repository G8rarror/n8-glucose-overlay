package com.n8.glucose

import org.json.JSONArray
import org.json.JSONObject
import java.time.OffsetDateTime
import kotlin.math.pow
import kotlin.math.sqrt

/** One CGM reading plus what was worked out from the readings before it. Times are epoch milliseconds. */
class Reading(val mgdl: Int, val time: Long, val direction: String?) {
    /** Change since the previous reading, per 5 minutes. */
    var delta: Double? = null
    /** Damped-trend estimate FORECAST_MINUTES ahead, with an 80% range. */
    var forecast: Double? = null
    var forecastLow: Double? = null
    var forecastHigh: Double? = null
    var rate: Double? = null
    var noisy = false
    var lowInMinutes: Int? = null
    var highInMinutes: Int? = null
    /** CGM low or near low and still falling: the real level may already be lower (sensor lag). */
    var lowNow = false
    /** Estimates and 80% ranges at SHORT_HORIZONS (5/10/15 minutes), same index; null when there is no estimate. */
    var ahead: Array<Double?>? = null
    var aheadLow: Array<Double?>? = null
    var aheadHigh: Array<Double?>? = null
    /** Sensor-quality check against the readings before; when flagged the estimate text is paused (notices are unaffected). */
    var quality = SensorQuality.Result()
    /** Every reading the poll returned (newest first, deduplicated, this one included), for LocalHistory; null when not from a poll. */
    var recent: List<Reading>? = null

    /** Middle, low and high at the given horizon: 20 is the main estimate, 5/10/15 the shorter ones; null for any other horizon. */
    fun estimateAt(minutes: Int): Triple<Double?, Double?, Double?>? {
        if (minutes == FORECAST_MINUTES) return Triple(forecast, forecastLow, forecastHigh)
        val i = SHORT_HORIZONS.indexOf(minutes)
        if (i < 0) return null
        return Triple(ahead?.getOrNull(i), aheadLow?.getOrNull(i), aheadHigh?.getOrNull(i))
    }

    val arrow: String get() = when (direction) {
        "DoubleUp" -> "↑↑"; "SingleUp" -> "↑"; "FortyFiveUp" -> "↗"; "Flat" -> "→"
        "FortyFiveDown" -> "↘"; "SingleDown" -> "↓"; "DoubleDown" -> "↓↓"; else -> "?"
    }

    companion object {
        const val FORECAST_MINUTES = 20
        val SHORT_HORIZONS = intArrayOf(5, 10, 15)
        /** Horizons the widget can show; the default is FORECAST_MINUTES. */
        val ESTIMATE_CHOICES = intArrayOf(5, 10, 15, 20)
        private val TREND_NAMES = arrayOf("None", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown", "NotComputable", "OutOfRange")

        /** Parses Nightscout entries (any order); returns the newest reading, analysed, or null for an empty array. */
        fun parse(json: String, now: Long): Reading? {
            val array = try { JSONArray(json) } catch (e: Exception) { throw IllegalArgumentException("Expected a JSON array.") }
            val readings = ArrayList<Reading>()
            for (i in 0 until array.length()) entry(array.optJSONObject(i), now)?.let { readings.add(it) }
            if (array.length() > 0 && readings.isEmpty()) throw IllegalArgumentException("No valid CGM entry or timestamp.")
            if (readings.isEmpty()) return null
            // Newest first; drop duplicate uploads of the same sensor reading (within 30 seconds).
            val ordered = ArrayList<Reading>()
            for (r in readings.sortedByDescending { it.time })
                if (ordered.isEmpty() || ordered.last().time - r.time >= 30_000) ordered.add(r)
            analyze(ordered)
            ordered[0].recent = ordered
            return ordered[0]
        }

        /** Every valid CGM reading in a Nightscout entries array, newest first and deduplicated; nothing analysed. Other entry kinds are skipped. */
        fun parseAll(json: String, now: Long): List<Reading> {
            val array = try { JSONArray(json) } catch (e: Exception) { throw IllegalArgumentException("Expected a JSON array.") }
            val readings = ArrayList<Reading>()
            for (i in 0 until array.length()) entry(array.optJSONObject(i), now)?.let { readings.add(it) }
            val ordered = ArrayList<Reading>()
            for (r in readings.sortedByDescending { it.time })
                if (ordered.isEmpty() || ordered.last().time - r.time >= 30_000) ordered.add(r)
            return ordered
        }

        private fun entry(entry: JSONObject?, now: Long): Reading? {
            if (entry == null) return null
            if (entry.has("type") && entry.optString("type") != "sgv") return null
            val sgv = entry.opt("sgv")?.toString()?.toIntOrNull() ?: return null
            if (sgv < 1 || sgv > 1000) return null
            val time = time(entry) ?: return null
            if (time > now + 120_000) return null
            var direction = entry.optString("direction", "").ifBlank { null }
            if (direction == null) {
                val trend = entry.opt("trend")?.toString()?.toIntOrNull()
                if (trend != null && trend in TREND_NAMES.indices) direction = TREND_NAMES[trend]
            }
            return Reading(sgv, time, direction)
        }

        private fun time(entry: JSONObject): Long? {
            for (key in arrayOf("date", "mills")) {
                val ms = entry.opt(key)?.toString()?.toLongOrNull()
                if (ms != null && ms > 0) return ms
            }
            for (key in arrayOf("dateString", "sysTime")) {
                val text = entry.optString(key, "")
                if (text.isNotEmpty()) try { return OffsetDateTime.parse(text).toInstant().toEpochMilli() } catch (e: Exception) { }
            }
            return null
        }

        /** Readings from another source (Dexcom Share), any order: newest first, deduplicated and analysed like Nightscout ones. Null when empty. */
        fun newestOf(readings: List<Reading>): Reading? {
            if (readings.isEmpty()) return null
            val ordered = ArrayList<Reading>()
            for (r in readings.sortedByDescending { it.time })
                if (ordered.isEmpty() || ordered.last().time - r.time >= 30_000) ordered.add(r)
            analyze(ordered)
            ordered[0].recent = ordered
            return ordered[0]
        }

        private fun analyze(readings: List<Reading>) {
            val newest = readings[0]
            newest.quality = SensorQuality.assess(readings)
            if (readings.size >= 2) {
                val gap = (newest.time - readings[1].time) / 60_000.0
                if (gap in 2.5..10.0) newest.delta = (newest.mgdl - readings[1].mgdl) * 5.0 / gap
            }
            window(readings, 30.5)?.let { TrendModel.apply(it) }
        }

        /** Contiguous readings (gaps of at most 7.5 minutes) within the given minutes; null if fewer than 3 or spanning under 9.5 minutes. */
        internal fun window(readings: List<Reading>, minutes: Double): List<Reading>? {
            val newest = readings[0]
            val window = arrayListOf(newest)
            for (i in 1 until readings.size) {
                if ((window.last().time - readings[i].time) / 60_000.0 > 7.5) break
                if ((newest.time - readings[i].time) / 60_000.0 > minutes) break
                window.add(readings[i])
            }
            return if (window.size < 3 || (newest.time - window.last().time) / 60_000.0 < 9.5) null else window
        }
    }
}

/**
 * Same damped-trend model as the Windows overlay (src/Forecast.cs): a Kalman filter over level and rate,
 * projected forward with the rate fading over time. Keep the constants in step with the PC version.
 */
object TrendModel {
    const val MEASUREMENT_VARIANCE = 16.0
    const val ACCELERATION_NOISE = 0.1
    const val DAMP_PER_MINUTE = 0.955
    const val Z80 = 1.2816
    const val NOISY_LIMIT = 25.0
    const val LOW_THRESHOLD = 70
    const val HIGH_THRESHOLD = 250
    const val THRESHOLD_HORIZON = 30
    const val LOW_WARN_RATE = -0.5
    /** Backtest-chosen defaults, matching TrendModel.Options in the Windows overlay. */
    const val MAX_SCALE = 4.0
    const val RANGE_Z = 1.8
    const val LOW_EDGE_Z = 0.0
    const val CHECK_BELOW = 85
    /** At or below this (now, or projected at the horizon) the damped trend is shown even when a fitted estimate is in use. */
    const val NEAR_LOW = 100
    /** The damped range at 5/10/15 minutes is RANGE_Z times these (same coverage as the 20-minute range in the PC evaluations). */
    val SHORT_RANGE_SCALE = doubleArrayOf(0.75, 0.9, 0.95)

    fun effectiveMinutes(h: Double) = DAMP_PER_MINUTE * (1 - DAMP_PER_MINUTE.pow(h)) / (1 - DAMP_PER_MINUTE)

    /** window is newest first. model: the fitted estimate to show, or null for the damped trend. */
    fun apply(window: List<Reading>, model: FittedModel? = LearnedEstimate.current) {
        val newest = window[0]
        val ordered = window.reversed()
        // Start from the first two readings (level and rate), so a fast rise or fall is not mistaken for noise.
        val dt0 = (ordered[1].time - ordered[0].time) / 60_000.0
        val r = MEASUREMENT_VARIANCE
        var g = ordered[1].mgdl.toDouble(); var v = (ordered[1].mgdl - ordered[0].mgdl) / dt0
        var pgg = r; var pgv = r / dt0; var pvv = 2 * r / (dt0 * dt0)
        var nis = 0.0; var updates = 0
        val q = ACCELERATION_NOISE
        for (i in 2 until ordered.size) {
            val dt = (ordered[i].time - ordered[i - 1].time) / 60_000.0
            g += v * dt
            val ngg = pgg + 2 * dt * pgv + dt * dt * pvv + q * dt * dt * dt / 3
            val ngv = pgv + dt * pvv + q * dt * dt / 2
            val nvv = pvv + q * dt
            pgg = ngg; pgv = ngv; pvv = nvv
            val innovation = ordered[i].mgdl - g
            val s = pgg + MEASUREMENT_VARIANCE
            nis += innovation * innovation / s; updates++
            val kg = pgg / s; val kv = pgv / s
            g += kg * innovation; v += kv * innovation
            pvv -= kv * pgv; pgg *= 1 - kg; pgv *= 1 - kg
        }
        newest.rate = v
        // Rougher readings than expected widen the range instead of hiding the estimate; hide only when chaotic.
        val roughness = nis / updates
        if (roughness > NOISY_LIMIT) { newest.noisy = true; return }
        val scale = minOf(MAX_SCALE, maxOf(1.0, roughness))
        pgg *= scale; pgv *= scale; pvv *= scale
        fun project(h: Double): Pair<Double, Double> {
            val k = effectiveMinutes(h)
            val variance = pgg + 2 * k * pgv + k * k * pvv + scale * (q * k * k * k / 3 + MEASUREMENT_VARIANCE)
            return Pair(g + v * k, sqrt(maxOf(0.0, variance)))
        }
        val (mean, sd) = project(Reading.FORECAST_MINUTES.toDouble())
        newest.forecast = mean; newest.forecastLow = mean - RANGE_Z * sd; newest.forecastHigh = mean + RANGE_Z * sd
        val damped20 = mean
        // A fitted estimate leans toward the person's usual level, partly because lows get treated. Near a low (at or below
        // NEAR_LOW now or at that horizon, or a projected low at 20 minutes) keep the damped trend, so the number never reads
        // calmer than the low notice. Same rule as src/Forecast.cs.
        if (model != null && damped20 >= LOW_THRESHOLD && minOf(newest.mgdl.toDouble(), damped20) > NEAR_LOW) {
            val (mid, low, high) = LearnedEstimate.estimate(model, window, v, scale)
            newest.forecast = mid; newest.forecastLow = low; newest.forecastHigh = high
        }
        val n = Reading.SHORT_HORIZONS.size
        val ahead = arrayOfNulls<Double>(n); val aheadLow = arrayOfNulls<Double>(n); val aheadHigh = arrayOfNulls<Double>(n)
        for (i in 0 until n) {
            val minutes = Reading.SHORT_HORIZONS[i]
            val (m, s) = project(minutes.toDouble())
            val z = RANGE_Z * (if (i < SHORT_RANGE_SCALE.size) SHORT_RANGE_SCALE[i] else 1.0)
            ahead[i] = m; aheadLow[i] = m - z * s; aheadHigh[i] = m + z * s
            val fit = model?.shortFor(minutes)
            if (fit != null && damped20 >= LOW_THRESHOLD && minOf(newest.mgdl.toDouble(), m) > NEAR_LOW) {
                val (mid, low, high) = LearnedEstimate.estimate(fit, window, v, scale)
                ahead[i] = mid; aheadLow[i] = low; aheadHigh[i] = high
            }
        }
        newest.ahead = ahead; newest.aheadLow = aheadLow; newest.aheadHigh = aheadHigh
        newest.lowNow = (newest.mgdl <= LOW_THRESHOLD && v <= 0) || (newest.mgdl <= CHECK_BELOW && v <= LOW_WARN_RATE)
        for (h in 1..THRESHOLD_HORIZON) {
            val (m, s) = project(h.toDouble())
            if (newest.lowInMinutes == null && !newest.lowNow && v <= LOW_WARN_RATE && m - LOW_EDGE_Z * s <= LOW_THRESHOLD) newest.lowInMinutes = h
            if (newest.highInMinutes == null && newest.mgdl < HIGH_THRESHOLD && v > 0 && m >= HIGH_THRESHOLD) newest.highInMinutes = h
        }
    }
}

/**
 * The shown 20-minute estimate when a fitted model is in use (same as src/Learned.cs on the PC; keep in step).
 * Low and high notices always stay with the damped trend. No "lows bounce back" term, on purpose: that bounce is
 * someone treating the low, and an estimate that assumes treatment would talk itself out of warning.
 */
object LearnedEstimate {
    const val FEATURE_COUNT = 8

    /** Shared plausibility check for the 20-minute fit and the shorter ones (FittedModel.IsValid on the PC). */
    fun validNumbers(coefficients: DoubleArray, low10: DoubleArray, high90: DoubleArray): Boolean {
        if (coefficients.size != FEATURE_COUNT || low10.size != 4 || high90.size != 4) return false
        if (coefficients.any { it.isNaN() || it.isInfinite() || kotlin.math.abs(it) > 1000 }) return false
        for (b in 0 until 4) if (low10[b].isNaN() || high90[b].isNaN() || low10[b] > 0 || high90[b] < 0 || high90[b] - low10[b] > 250) return false
        return true
    }

    /** The fitted model in use, or null to show the damped trend (the default for everyone until they fit one). */
    @Volatile var current: FittedModel? = null

    /** The developer's first fit (30 days to 11-26-2026); used by the tests, never by default. */
    val REFERENCE = FittedModel(
        doubleArrayOf(3.2571, 7.7801, -1.8074, -1.6791, 2.9796, -12.6265, 10.8305, -0.2176),
        doubleArrayOf(-18.6, -19.6, -22.8, -37.2), doubleArrayOf(21.6, 25.9, 35.2, 44.3),
        "2026-11-26T22:00:00Z", 30.0, 8443, 16.6, 18.4, 18.8, 4, 79)

    /** window newest first and contiguous; rate from the Kalman filter. */
    fun features(window: List<Reading>, rate: Double): DoubleArray {
        val newest = window[0]
        val g = newest.mgdl.toDouble()
        val lastStep = if (window.size > 1) (newest.mgdl - window[1].mgdl) / maxOf(1.0, (newest.time - window[1].time) / 60_000.0) else rate
        return doubleArrayOf(1.0, rate, rate * kotlin.math.abs(rate) / 2, bend(window) * 10, lastStep, (g - 120) / 100, maxOf(0.0, g - 200) / 100, rate * (g - 120) / 100)
    }

    fun speed(rate: Double): Int { val a = kotlin.math.abs(rate); return if (a < 0.5) 0 else if (a < 1) 1 else if (a < 2) 2 else 3 }

    /** roughness widens the range as the damped trend's does. */
    fun estimate(model: FittedModel, window: List<Reading>, rate: Double, roughness: Double) =
        estimate(model.coefficients, model.low10, model.high90, window, rate, roughness)
    fun estimate(fit: HorizonFit, window: List<Reading>, rate: Double, roughness: Double) =
        estimate(fit.coefficients, fit.low10, fit.high90, window, rate, roughness)

    private fun estimate(coefficients: DoubleArray, low10: DoubleArray, high90: DoubleArray, window: List<Reading>, rate: Double, roughness: Double): Triple<Double, Double, Double> {
        val x = features(window, rate)
        var change = 0.0
        for (i in 0 until FEATURE_COUNT) change += coefficients[i] * x[i]
        val mid = window[0].mgdl + change
        val b = speed(rate)
        val widen = sqrt(maxOf(1.0, roughness))
        return Triple(mid, mid + low10[b] * widen, mid + high90[b] * widen)
    }

    /** Second derivative (mg/dL/min²) of a least-squares quadratic; 0 with under 4 readings or under 15 minutes. */
    fun bend(window: List<Reading>): Double {
        val newest = window[0]
        val n = minOf(window.size, 6)
        if (n < 4 || (newest.time - window[n - 1].time) / 60_000.0 < 14.5) return 0.0
        val a = Array(3) { DoubleArray(4) }
        for (m in 0 until n) {
            val x = (window[m].time - newest.time) / 60_000.0
            val p = doubleArrayOf(1.0, x, x * x)
            for (r in 0 until 3) { a[r][3] += p[r] * window[m].mgdl; for (c in 0 until 3) a[r][c] += p[r] * p[c] }
        }
        for (c in 0 until 3) {
            var piv = c
            for (r in c + 1 until 3) if (kotlin.math.abs(a[r][c]) > kotlin.math.abs(a[piv][c])) piv = r
            if (kotlin.math.abs(a[piv][c]) < 1e-12) return 0.0
            val t = a[c]; a[c] = a[piv]; a[piv] = t
            for (r in c + 1 until 3) { val f = a[r][c] / a[c][c]; for (k in c until 4) a[r][k] -= f * a[c][k] }
        }
        return 2 * a[2][3] / a[2][2]
    }
}

/** Text for the widget and notification, shared so both always agree. */
object Format {
    const val MMOL = 18.0182
    fun value(mgdl: Int, mmol: Boolean) = if (mmol) "%.1f".format(java.util.Locale.ROOT, mgdl / MMOL) else mgdl.toString()
    fun unit(mmol: Boolean) = if (mmol) "mmol/L" else "mg/dL"
    private fun num(x: Double, mmol: Boolean) = if (mmol) "%.1f".format(java.util.Locale.ROOT, x / MMOL) else Math.round(x).toString()

    fun delta(r: Reading, mmol: Boolean): String? {
        val d = r.delta ?: return null
        var text = if (mmol) "%.1f".format(java.util.Locale.ROOT, d / MMOL) else Math.round(d).toString()
        if (text == "-0" || text == "-0.0") text = text.substring(1)
        return (if (text.startsWith("-")) "" else "+") + text + " / 5m"
    }

    /** The estimate at the chosen horizon (5/10/15/20 minutes), labelled; null for an unknown horizon. */
    fun estimate(r: Reading, mmol: Boolean, minutes: Int = Reading.FORECAST_MINUTES): String? {
        if (r.quality.flagged) return r.quality.text(mmol)
        if (r.noisy) return "est. — noisy readings"
        val (m, lo, hi) = r.estimateAt(minutes) ?: return null
        if (m == null || lo == null || hi == null) return null
        val range = when {
            hi < 40 -> if (mmol) "<2.2" else "<40"
            lo > 400 -> if (mmol) ">22.2" else ">400"
            else -> (if (lo < 40) "<" + num(40.0, mmol) else num(lo, mmol)) + "–" + (if (hi > 400) ">" + num(400.0, mmol) else num(hi, mmol))
        }
        val tail = " in ${minutes}m"
        val mid: Double = m
        // Outside the CGM's 40-400 range the middle says it all; otherwise middle first, then the range.
        if (mid < 40) return "est. " + (if (mmol) "<2.2" else "<40") + tail
        if (mid > 400) return "est. " + (if (mmol) ">22.2" else ">400") + tail
        return "est. ~${num(mid, mmol)} ($range)$tail"
    }

    fun threshold(r: Reading, mmol: Boolean): String? {
        fun t(x: Int) = if (mmol) "%.1f".format(java.util.Locale.ROOT, x / MMOL) else x.toString()
        if (r.lowNow) return "Low possible now · check finger stick"
        r.lowInMinutes?.let { return "Heading below ${t(TrendModel.LOW_THRESHOLD)} in ~${it}m · estimate" }
        r.highInMinutes?.let { return "Above ${t(TrendModel.HIGH_THRESHOLD)} likely in ~${it}m · estimate" }
        return null
    }

    fun age(ms: Long): String {
        if (ms < 0) return "clock ahead"
        val s = ms / 1000
        return when {
            s < 60 -> "${s}s ago"
            s < 3600 -> "${s / 60}m ago"
            s < 86400 -> "${s / 3600}h ${(s % 3600) / 60}m ago"
            else -> "${s / 86400}d ago"
        }
    }

    fun iob(iob: Double): String {
        val text = "%.2f".format(java.util.Locale.ROOT, iob)
        return if (text == "-0.00") "0.00" else text
    }
}
