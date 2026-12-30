package com.n8.glucose

import org.json.JSONArray
import org.json.JSONObject
import java.time.Instant
import kotlin.math.abs

/** A 20-minute estimate fitted to one person's CGM history (same as FittedModel in src/Learned.cs). */
class FittedModel(
    val coefficients: DoubleArray,
    /** 10th and 90th percentile misses by speed: under 0.5, 0.5-1, 1-2, 2+ mg/dL/min. */
    val low10: DoubleArray,
    val high90: DoubleArray,
    val fittedUtc: String = "",
    val days: Double = 0.0,
    val samples: Int = 0,
    /** Average 20-minute miss on weeks it was not fitted on, and the same for the damped trend and "no change". */
    val fittedMiss: Double = 0.0,
    val dampedMiss: Double = 0.0,
    val noChangeMiss: Double = 0.0,
    val weeksBetter: Int = 0,
    val inRangePercent: Int = 0,
    /** 5/10/15-minute fits that beat the damped trend at their horizon; null for fits made before 1.3.0 (those horizons stay damped). */
    val short: List<HorizonFit>? = null,
) {
    fun shortFor(minutes: Int): HorizonFit? = short?.firstOrNull { it.minutes == minutes && it.isValid() }

    fun isValid(): Boolean = LearnedEstimate.validNumbers(coefficients, low10, high90)

    fun fittedMillis(): Long? = try { Instant.parse(fittedUtc).toEpochMilli() } catch (e: Exception) { null }

    fun toJson(): String = JSONObject().apply {
        put("coefficients", JSONArray(coefficients.toList())); put("low10", JSONArray(low10.toList())); put("high90", JSONArray(high90.toList()))
        put("fittedUtc", fittedUtc); put("days", days); put("samples", samples); put("fittedMiss", fittedMiss); put("dampedMiss", dampedMiss)
        put("noChangeMiss", noChangeMiss); put("weeksBetter", weeksBetter); put("inRangePercent", inRangePercent)
        short?.let { list -> put("short", JSONArray().apply { list.forEach { put(it.toJsonObject()) } }) }
    }.toString()

    companion object {
        /** null when missing, damaged or implausible: the damped trend is shown instead. */
        fun fromJson(text: String?): FittedModel? = try {
            if (text == null) null else {
                val o = JSONObject(text)
                fun arr(k: String) = o.getJSONArray(k).let { a -> DoubleArray(a.length()) { a.getDouble(it) } }
                val short = o.optJSONArray("short")?.let { a -> (0 until a.length()).mapNotNull { HorizonFit.fromJsonObject(a.optJSONObject(it)) }.ifEmpty { null } }
                FittedModel(arr("coefficients"), arr("low10"), arr("high90"), o.optString("fittedUtc"), o.optDouble("days"), o.optInt("samples"),
                    o.optDouble("fittedMiss"), o.optDouble("dampedMiss"), o.optDouble("noChangeMiss"), o.optInt("weeksBetter"), o.optInt("inRangePercent"), short)
                    .takeIf { it.isValid() }
            }
        } catch (e: Exception) { null }
    }
}

/** A fit for a shorter horizon: same features and range shape as the 20-minute fit (HorizonFit in src/Learned.cs). */
class HorizonFit(
    val minutes: Int,
    val coefficients: DoubleArray,
    val low10: DoubleArray,
    val high90: DoubleArray,
    /** Average miss on weeks it was not fitted on, and the damped trend's at the same horizon. */
    val fittedMiss: Double = 0.0,
    val dampedMiss: Double = 0.0,
) {
    fun isValid() = minutes > 0 && minutes < Reading.FORECAST_MINUTES && LearnedEstimate.validNumbers(coefficients, low10, high90)

    fun toJsonObject(): JSONObject = JSONObject().apply {
        put("minutes", minutes); put("coefficients", JSONArray(coefficients.toList())); put("low10", JSONArray(low10.toList())); put("high90", JSONArray(high90.toList()))
        put("fittedMiss", fittedMiss); put("dampedMiss", dampedMiss)
    }

    companion object {
        /** null when damaged or implausible. */
        fun fromJsonObject(o: JSONObject?): HorizonFit? = try {
            if (o == null) null else {
                fun arr(k: String) = o.getJSONArray(k).let { a -> DoubleArray(a.length()) { a.getDouble(it) } }
                HorizonFit(o.getInt("minutes"), arr("coefficients"), arr("low10"), arr("high90"), o.optDouble("fittedMiss"), o.optDouble("dampedMiss")).takeIf { it.isValid() }
            }
        } catch (e: Exception) { null }
    }
}

/**
 * "Fit to my data", as on the PC (ModelFitter in src/Learned.cs; keep in step): least absolute deviations on the
 * downloaded history, scored on four blocks of about a week, each by a model fitted on the other three. Only offered
 * when it beats the damped trend overall and in at least three of the four blocks. Runs on the phone; nothing is uploaded.
 */
object ModelFitter {
    const val FOLDS = 4
    const val MIN_SAMPLES = 2000
    const val MIN_DAYS = 14.0
    const val MIN_GAIN = 0.2
    const val FIT_DAYS = 30

    class Result {
        var model: FittedModel? = null
        var usable = false
        var reason: String? = null
        var days = 0.0
        var samples = 0
        val foldFitted = DoubleArray(FOLDS)
        val foldDamped = DoubleArray(FOLDS)
        /** Average miss of the fit already in use on the same estimates; null when none was passed or it is invalid. */
        var currentMiss: Double? = null
    }

    enum class AutoAction { KEEP, USE, REVERT }

    /**
     * The automatic refit. Use the new fit only when it passed every check and is no worse than the fit in use on the same
     * readings; go back to the damped trend when the fit in use no longer beats it; otherwise change nothing. Same as Windows.
     */
    fun decide(r: Result?, current: FittedModel?): AutoAction {
        val model = r?.model ?: return AutoAction.KEEP
        val currentMiss = r.currentMiss
        val hasCurrent = current != null && currentMiss != null
        val allowance = if (hasCurrent && current!!.short == null && model.short != null) MIN_GAIN else 0.0
        if (r.usable && (!hasCurrent || model.fittedMiss <= currentMiss!! + allowance)) return AutoAction.USE
        if (hasCurrent && currentMiss!! > model.dampedMiss) return AutoAction.REVERT
        return AutoAction.KEEP
    }

    /**
     * Flexible schedule, as on Windows. With a fit in use: due when the newer of the fit date and the last check is REFIT_DAYS
     * old. Without one: due daily, so the first fit lands as soon as LocalHistory reaches MIN_DAYS.
     */
    const val REFIT_DAYS = 7
    fun refitDue(now: Long, fitted: Long?, lastCheck: Long?): Boolean {
        if (fitted == null) return lastCheck == null || now - lastCheck >= 86_400_000L
        val last = maxOf(fitted, lastCheck ?: 0L)
        return now - last >= REFIT_DAYS * 86_400_000L
    }

    private class Sample(val g: Int, val v: Double, val x: DoubleArray, val damped: Double, val target: Double, val fold: Int,
                         val shortTarget: Array<Double?>, val shortDamped: DoubleArray)

    /** readings: any order; duplicates within 30 seconds are dropped. */
    fun fit(readings: List<Reading>, nowMillis: Long = System.currentTimeMillis(), current: FittedModel? = null): Result {
        val d = ArrayList<Reading>()
        for (r in readings.sortedBy { it.time })
            if (d.isEmpty() || r.time - d.last().time >= 30_000) d.add(Reading(r.mgdl, r.time, r.direction))
        val result = Result()
        if (d.size < 2) { result.reason = "No CGM history came back."; return result }
        val span = (d.last().time - d[0].time) / 86_400_000.0
        result.days = span
        val samples = ArrayList<Sample>()
        for (i in d.indices) {
            val w = ArrayList<Reading>()
            var k = i
            while (k >= 0 && w.size < 6) { w.add(Reading(d[k].mgdl, d[k].time, d[k].direction)); k-- }
            val window = Reading.window(w, 30.5) ?: continue
            TrendModel.apply(window, null)
            val newest = window[0]
            val forecast = newest.forecast ?: continue
            val rate = newest.rate ?: continue
            val j = at(d, d[i].time + Reading.FORECAST_MINUTES * 60_000L, i + 1) ?: continue
            val fold = if (span <= 0) 0 else minOf(FOLDS - 1, (((d[i].time - d[0].time) / 86_400_000.0) / (span / FOLDS)).toInt())
            val n = Reading.SHORT_HORIZONS.size
            val shortTarget = arrayOfNulls<Double>(n); val shortDamped = DoubleArray(n)
            for (h in 0 until n) {
                at(d, d[i].time + Reading.SHORT_HORIZONS[h] * 60_000L, i + 1)?.let { shortTarget[h] = d[it].mgdl.toDouble() }
                shortDamped[h] = newest.ahead?.getOrNull(h) ?: newest.mgdl.toDouble()
            }
            samples.add(Sample(d[i].mgdl, rate, LearnedEstimate.features(window, rate), forecast, d[j].mgdl.toDouble(), fold, shortTarget, shortDamped))
        }
        result.samples = samples.size
        if (span < MIN_DAYS || samples.size < MIN_SAMPLES) {
            result.reason = "Not enough history: " + "%.1f".format(java.util.Locale.ROOT, span) + " days and ${samples.size} usable estimates. A fit needs at least 14 days of mostly unbroken CGM readings and $MIN_SAMPLES estimates."
            return result
        }
        var fitted = 0.0; var dampedSum = 0.0; var none = 0.0; var count = 0; var inRange = 0
        val foldCount = IntArray(FOLDS)
        for (k in 0 until FOLDS) {
            val train = samples.filter { it.fold != k }
            if (train.size < 100) continue
            val model = train(train)
            for (s in samples) {
                if (s.fold != k) continue
                val mid = s.g + dot(model.coefficients, s.x)
                val b = LearnedEstimate.speed(s.v)
                val miss = abs(mid - s.target); val dmiss = abs(s.damped - s.target)
                fitted += miss; dampedSum += dmiss; none += abs(s.g - s.target); count++
                if (s.target >= mid + model.low10[b] && s.target <= mid + model.high90[b]) inRange++
                result.foldFitted[k] += miss; result.foldDamped[k] += dmiss; foldCount[k]++
            }
        }
        var better = 0
        for (k in 0 until FOLDS) if (foldCount[k] > 0) {
            result.foldFitted[k] /= foldCount[k]; result.foldDamped[k] /= foldCount[k]
            if (result.foldFitted[k] < result.foldDamped[k]) better++
        }
        if (current != null && current.isValid() && samples.isNotEmpty())
            result.currentMiss = round(samples.sumOf { abs(it.g + dot(current.coefficients, it.x) - it.target) } / samples.size, 2)
        val base = train(samples)
        val c = maxOf(1, count)
        val final = FittedModel(base.coefficients, base.low10, base.high90, Instant.ofEpochMilli(nowMillis / 1000 * 1000).toString(), round(span, 1), samples.size,
            round(fitted / c, 2), round(dampedSum / c, 2), round(none / c, 2), better, 100 * inRange / c, shortFits(samples))
        result.model = final
        val probe = probe(final)
        when {
            !final.isValid() -> result.reason = "The fit came out implausible (extreme or missing numbers)."
            probe != null -> result.reason = probe
            final.fittedMiss > final.dampedMiss - MIN_GAIN -> result.reason = "It did not beat the damped trend by enough (${f(final.fittedMiss)} vs ${f(final.dampedMiss)} mg/dL average miss)."
            better < FOLDS - 1 -> result.reason = "It beat the damped trend in only $better of $FOLDS weeks; not consistent enough."
            else -> result.usable = true
        }
        return result
    }

    private fun probe(m: FittedModel): String? {
        fun mid(values: IntArray): Double {
            val t0 = 1_767_268_800_000L
            val w = values.mapIndexed { k, v -> Reading(v, t0 - 300_000L * k, null) }
            TrendModel.apply(w, null)
            return LearnedEstimate.estimate(m, w, w[0].rate ?: 0.0, 1.0).first
        }
        if (abs(mid(intArrayOf(120, 120, 120, 120, 120, 120)) - 120) > 20) return "It moved a steady 120 by more than 20 mg/dL in 20 minutes."
        if (mid(intArrayOf(150, 160, 170, 180, 190, 200)) >= 150) return "It did not project a steady fall lower."
        if (mid(intArrayOf(150, 140, 130, 120, 110, 100)) <= 150) return "It did not project a steady rise higher."
        return null
    }

    /**
     * 5/10/15-minute fits, each scored like the 20-minute one (out of fold, against the damped trend at that horizon) and kept
     * only when better overall and in at least FOLDS - 1 blocks. Same as ShortFits in src/Learned.cs.
     */
    private fun shortFits(samples: List<Sample>): List<HorizonFit>? {
        val kept = ArrayList<HorizonFit>()
        for (h in Reading.SHORT_HORIZONS.indices) {
            val usable = samples.filter { it.shortTarget[h] != null }
            if (usable.size < MIN_SAMPLES) continue
            val target = { s: Sample -> s.shortTarget[h]!! }
            var fitted = 0.0; var damped = 0.0; var count = 0; var better = 0
            for (k in 0 until FOLDS) {
                val train = usable.filter { it.fold != k }
                val test = usable.filter { it.fold == k }
                if (train.size < 100 || test.isEmpty()) continue
                val model = train(train, target)
                var f = 0.0; var dd = 0.0
                for (s in test) { f += abs(s.g + dot(model.coefficients, s.x) - target(s)); dd += abs(s.shortDamped[h] - target(s)) }
                fitted += f; damped += dd; count += test.size
                if (f < dd) better++
            }
            if (count == 0 || fitted >= damped || better < FOLDS - 1) continue
            val final = train(usable, target)
            val fit = HorizonFit(Reading.SHORT_HORIZONS[h], final.coefficients, final.low10, final.high90, round(fitted / count, 2), round(damped / count, 2))
            if (fit.isValid()) kept.add(fit)
        }
        return kept.ifEmpty { null }
    }

    private fun train(samples: List<Sample>, target: (Sample) -> Double = { it.target }): FittedModel {
        val beta = fitL1(samples.map { it.x }, samples.map { target(it) - it.g })
        val res = Array(4) { ArrayList<Double>() }
        val all = ArrayList<Double>()
        for (s in samples) { val r = target(s) - s.g - dot(beta, s.x); res[LearnedEstimate.speed(s.v)].add(r); all.add(r) }
        all.sort()
        val low = DoubleArray(4); val high = DoubleArray(4)
        for (b in 0 until 4) {
            val l = if (res[b].size >= 50) res[b] else all
            l.sort()
            low[b] = minOf(0.0, round(l[(l.size * 0.1).toInt()], 1)); high[b] = maxOf(0.0, round(l[(l.size * 0.9).toInt()], 1))
        }
        return FittedModel(DoubleArray(beta.size) { round(beta[it], 4) }, low, high)
    }

    private fun at(d: List<Reading>, target: Long, from: Int): Int? {
        var best = -1
        var k = from
        while (k < d.size && d[k].time <= target + 150_000L) {
            if (d[k].time >= target - 150_000L && (best < 0 || abs(d[k].time - target) < abs(d[best].time - target))) best = k
            k++
        }
        return if (best < 0) null else best
    }

    private fun dot(a: DoubleArray, b: DoubleArray): Double { var t = 0.0; for (i in a.indices) t += a[i] * b[i]; return t }

    /** Half-even, as .NET's Math.Round, so both apps store the same numbers. */
    private fun round(v: Double, digits: Int): Double { val p = Math.pow(10.0, digits.toDouble()); return Math.rint(v * p) / p }

    private fun fitL1(xs: List<DoubleArray>, ys: List<Double>): DoubleArray {
        val p = xs[0].size
        val w = DoubleArray(ys.size) { 1.0 }
        var beta = DoubleArray(p)
        for (iteration in 0 until 40) {
            val a = Array(p) { DoubleArray(p) }; val b = DoubleArray(p)
            for (m in ys.indices) for (r in 0 until p) { b[r] += w[m] * xs[m][r] * ys[m]; for (c in 0 until p) a[r][c] += w[m] * xs[m][r] * xs[m][c] }
            for (r in 0 until p) a[r][r] += 1e-6 * (a[r][r] + 1)
            beta = solve(a, b, p) ?: break
            for (m in ys.indices) w[m] = 1 / maxOf(abs(ys[m] - dot(beta, xs[m])), 1.0)
        }
        return beta
    }

    private fun solve(a: Array<DoubleArray>, b: DoubleArray, p: Int): DoubleArray? {
        for (c in 0 until p) {
            var piv = c
            for (r in c + 1 until p) if (abs(a[r][c]) > abs(a[piv][c])) piv = r
            if (abs(a[piv][c]) < 1e-12) return null
            val t = a[c]; a[c] = a[piv]; a[piv] = t
            val tb = b[c]; b[c] = b[piv]; b[piv] = tb
            for (r in c + 1 until p) {
                val f = a[r][c] / a[c][c]
                for (k in c until p) a[r][k] -= f * a[c][k]
                b[r] -= f * b[c]
            }
        }
        val x = DoubleArray(p)
        for (r in p - 1 downTo 0) { var t = b[r]; for (k in r + 1 until p) t -= a[r][k] * x[k]; x[r] = t / a[r][r] }
        return x
    }

    private fun f(v: Double) = "%.1f".format(java.util.Locale.ROOT, v)

    fun report(r: Result, mmol: Boolean): String {
        fun u(v: Double) = if (mmol) "%.1f mmol/L".format(java.util.Locale.ROOT, v / 18.0182) else "%.1f mg/dL".format(java.util.Locale.ROOT, v)
        val b = StringBuilder()
        b.append("History: ${f(r.days)} days, ${r.samples} estimates checked against the reading 20 minutes later.\n")
        r.model?.let { m ->
            b.append("\nAverage miss on weeks each version was not fitted on:\n")
            b.append("• Fitted to this history: ${u(m.fittedMiss)}\n")
            b.append("• Damped trend (built in): ${u(m.dampedMiss)}\n")
            b.append("• Assume no change: ${u(m.noChangeMiss)}\n")
            b.append("Better than the damped trend in ${m.weeksBetter} of $FOLDS weeks. The range held the later reading ${m.inRangePercent}% of the time (aim: about 80%).\n")
            m.short?.let { list -> b.append("Shorter estimates also fitted (they beat the damped trend at their horizon): ${list.joinToString(", ") { "${it.minutes} min" }}.\n") }
        }
        b.append("\n").append(if (r.usable) "This fit passed every check." else "Not offered: ${r.reason}").append("\n")
        b.append("Low and high notices are unchanged; they always use the damped trend.")
        return b.toString()
    }
}
