package com.n8.glucose

import java.time.Instant
import java.time.ZoneId
import kotlin.math.abs

/**
 * Summaries of saved readings for the Glucose and Estimate screens. Descriptive only: no dosing advice, no alerts.
 * Ranges follow the usual CGM consensus (70-180 mg/dL in range; below 54 and above 250 shown separately).
 */
object Stats {
    const val VERY_LOW = 54
    const val LOW = 70
    const val HIGH = 180
    const val VERY_HIGH = 250
    private const val FIVE_MIN = 300_000L

    class Range(
        val count: Int, val veryLow: Double, val low: Double, val inRange: Double, val high: Double, val veryHigh: Double,
        val mean: Double, val gmi: Double, val coverage: Double, val lowsPerWeek: Double, val days: Double,
    )

    /** Time in each range (fractions of readings), mean, GMI, how much of the period has readings, and lows per week. Null when empty. */
    fun range(readings: List<Reading>, from: Long, to: Long): Range? {
        val r = readings.filter { it.time in from..to }.sortedBy { it.time }
        if (r.isEmpty()) return null
        var vl = 0; var l = 0; var ok = 0; var h = 0; var vh = 0; var sum = 0.0
        for (x in r) {
            sum += x.mgdl
            when {
                x.mgdl < VERY_LOW -> vl++
                x.mgdl < LOW -> l++
                x.mgdl <= HIGH -> ok++
                x.mgdl <= VERY_HIGH -> h++
                else -> vh++
            }
        }
        val n = r.size.toDouble()
        val mean = sum / n
        val span = (r.last().time - r.first().time).coerceAtLeast(FIVE_MIN)
        val days = span / 86_400_000.0
        val expected = (to - from) / FIVE_MIN.toDouble()
        return Range(r.size, vl / n, l / n, ok / n, h / n, vh / n, mean, gmi(mean), (n / expected).coerceAtMost(1.0),
            lowEpisodes(r) / maxOf(days, 1.0) * 7, days)
    }

    /** Glucose management indicator (%), estimated A1c from mean glucose (Bergenstal 2018). */
    fun gmi(meanMgdl: Double) = 3.31 + 0.02392 * meanMgdl

    /** Low episodes: below LOW for at least 15 minutes, readings no more than 15 minutes apart; ends when back at or above LOW. */
    fun lowEpisodes(oldestFirst: List<Reading>): Int {
        var episodes = 0; var start: Long? = null; var last = 0L; var counted = false
        for (x in oldestFirst) {
            if (start != null && x.time - last > 15 * 60_000L) { start = null; counted = false }
            if (x.mgdl < LOW) {
                if (start == null) { start = x.time; counted = false }
                if (!counted && x.time - start >= 15 * 60_000L) { episodes++; counted = true }
            } else { start = null; counted = false }
            last = x.time
        }
        return episodes
    }

    /** One time-of-day slot: percentiles of the readings in it. */
    class Bin(val minute: Int, val p10: Double, val p25: Double, val p50: Double, val p75: Double, val p90: Double)

    /** Daily pattern: readings grouped by local time of day into slots; slots with fewer than 5 readings are null. */
    fun pattern(readings: List<Reading>, zone: ZoneId, slotMinutes: Int = 30): List<Bin?> {
        val slots = 1440 / slotMinutes
        val groups = Array(slots) { ArrayList<Int>() }
        for (x in readings) {
            val t = Instant.ofEpochMilli(x.time).atZone(zone)
            groups[((t.hour * 60 + t.minute) / slotMinutes).coerceIn(0, slots - 1)].add(x.mgdl)
        }
        return groups.mapIndexed { i, g ->
            if (g.size < 5) null else {
                val s = g.sorted()
                fun p(q: Double): Double { val k = q * (s.size - 1); val lo = k.toInt(); val f = k - lo; return s[lo] + (s[minOf(lo + 1, s.size - 1)] - s[lo]) * f }
                Bin(i * slotMinutes + slotMinutes / 2, p(0.10), p(0.25), p(0.50), p(0.75), p(0.90))
            }
        }
    }

    class Accuracy(val minutes: Int, val count: Int, val miss: Double, val noChangeMiss: Double, val inRange: Double)

    /**
     * Scores the estimate on saved readings: for each reading, the estimate made from it and the readings before it, against the
     * reading actually taken that many minutes later (within 2.5 minutes). Readings where the widget would show no estimate
     * (noisy, sensor-quality pause) are skipped, as on the widget. model: the estimate in use (null: damped trend).
     */
    fun accuracy(oldestFirst: List<Reading>, minutes: Int, model: FittedModel?): Accuracy? {
        val times = LongArray(oldestFirst.size) { oldestFirst[it].time }
        var n = 0; var miss = 0.0; var still = 0.0; var inside = 0
        for (i in 2 until oldestFirst.size) {
            val target = times[i] + minutes * 60_000L
            var k = java.util.Arrays.binarySearch(times, target)
            if (k < 0) k = -k - 1
            var actual: Int? = null; var best = Long.MAX_VALUE
            for (j in maxOf(0, k - 1)..minOf(times.size - 1, k)) {
                val d = abs(times[j] - target)
                if (d <= 150_000 && d < best) { best = d; actual = oldestFirst[j].mgdl }
            }
            if (actual == null) continue
            val back = ArrayList<Reading>(SensorQuality.READINGS_NEEDED)
            var j = i
            while (j >= 0 && back.size < SensorQuality.READINGS_NEEDED) { back.add(Reading(oldestFirst[j].mgdl, times[j], null)); j-- }
            if (SensorQuality.assess(back).flagged) continue
            val window = Reading.window(back, 30.5) ?: continue
            TrendModel.apply(window, model)
            val newest = window[0]
            if (newest.noisy) continue
            val (m, lo, hi) = newest.estimateAt(minutes) ?: continue
            if (m == null || lo == null || hi == null) continue
            n++; miss += abs(m - actual); still += abs(newest.mgdl - actual).toDouble()
            if (actual >= lo && actual <= hi) inside++
        }
        return if (n == 0) null else Accuracy(minutes, n, miss / n, still / n, inside.toDouble() / n)
    }
}
