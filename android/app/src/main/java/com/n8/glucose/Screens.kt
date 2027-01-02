package com.n8.glucose

import android.app.Activity
import android.graphics.Typeface
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import java.util.concurrent.Executor

/** One tab of the app: a view, refreshed when shown and every 30 seconds while visible. */
abstract class Screen(val a: Activity, val worker: Executor) {
    val ui = Ui(a)
    protected val body = ui.column(16)
    val view: View = ScrollView(a).apply { addView(body); isFillViewport = true }
    abstract fun refresh()
    protected val mmol get() = Store.mmol(a)
    protected fun later(work: () -> Unit) = a.runOnUiThread { if (!a.isFinishing) work() }

    /** Big current reading at the top of a screen: value, arrow, then a line of facts. */
    inner class Header {
        val value = ui.text("—", 52f, Palette.TEXT, true).apply { includeFontPadding = false }
        val arrow = ui.text("", 32f, Palette.TEAL)
        val sub = ui.text("", 13f, Palette.MUTED)
        val status = ui.text("", 13f, Palette.AMBER, true).apply { visibility = View.GONE }
        val view = ui.column().apply {
            addView(ui.row().apply { addView(value); addView(arrow.apply { setPadding(ui.dp(10), 0, 0, 0) }) })
            addView(sub); addView(status)
        }
    }
}

/** Glucose: current reading, a chart of 3 hours to 7 days, then time in range, average, GMI, lows and the daily pattern. */
class GlucoseScreen(a: Activity, worker: Executor) : Screen(a, worker) {
    private val header = Header()
    private val hours = listOf(3, 6, 12, 24, 168)
    private var span = 1
    private val periods = listOf(7, 14, 30, 90)
    private var period = 1
    private val chart = ChartView(a, 230)
    private val stats = ui.column()
    private val pattern = ChartView(a, 190)
    private val patternTitle = ui.heading("")
    private val patternNote = ui.text("", 12f, Palette.FAINT)
    private var readings: List<Reading> = emptyList()

    init {
        body.addView(header.view)
        body.addView(ui.segment(hours.map { if (it < 48) "$it h" else "${it / 24} d" }, span) { span = it; drawChart() })
        body.addView(chart)
        body.addView(ui.segment(periods.map { "$it days" }, period) { period = it; refresh() }.apply { setPadding(0, ui.dp(16), 0, 0) })
        body.addView(stats)
        body.addView(ui.card().apply {
            addView(patternTitle)
            addView(pattern.apply { setPadding(0, ui.dp(6), 0, 0) })
            addView(patternNote)
        })
        body.addView(ui.text("A display only. Rely on the CGM, its app and the pump for alarms and treatment decisions.", 12f, Palette.FAINT).apply { setPadding(0, ui.dp(14), 0, ui.dp(8)) })
    }

    override fun refresh() {
        showHeader(a, header)
        val days = periods[period]
        worker.execute {
            val now = System.currentTimeMillis()
            val all = try { Store.history(a).since(now - LocalHistory.KEEP_DAYS * 86_400_000L) } catch (e: Exception) { emptyList() }
            val from = now - days * 86_400_000L
            val range = Stats.range(all, from, now)
            val bins = Stats.pattern(all.filter { it.time >= from }, java.time.ZoneId.systemDefault())
            later { readings = all; drawChart(); showStats(range, days); showPattern(bins, days, range) }
        }
    }

    private fun drawChart() {
        val now = System.currentTimeMillis()
        val h = hours[span]
        val to = now + (if (h <= 6) Reading.FORECAST_MINUTES * 60_000L else 0L)
        val from = now - h * 3_600_000L
        val snapshot = Store.loadSnapshot(a)
        val m = mmol
        val label: (Long) -> String = if (h > 24) { t -> ui.day(t) } else { t -> ui.time(t) }
        chart.timeAt = { x, w -> from + ((x - 30 * ui.d) / (w - 36 * ui.d) * (to - from)).toLong() }
        chart.drawer = { canvas, w, hh, d, scrub ->
            Charts.glucose(canvas, w, hh, d, readings, from, to, m, true, { t -> if (scrub != null) ui.time(t) else label(t) }, scrub, if (h <= 6) snapshot.reading else null)
        }
    }

    private fun showStats(r: Stats.Range?, days: Int) {
        stats.removeAllViews()
        if (r == null) {
            stats.addView(ui.card().apply { addView(ui.text("No readings saved for the last $days days yet. They are saved as they arrive; a Dexcom Clarity export (Settings) adds older ones.", 13f, Palette.MUTED)) })
            return
        }
        val m = mmol
        stats.addView(ui.card().apply {
            addView(ui.heading("Time in range · $days days"))
            addView(ui.bar(listOf(r.veryLow to Palette.DEEP_CORAL, r.low to Palette.CORAL, r.inRange to Palette.TEAL, r.high to Palette.AMBER, r.veryHigh to Palette.ORANGE)))
            addView(ui.row().apply {
                setPadding(0, ui.dp(10), 0, 0)
                addView(ui.text(ui.percent(r.inRange), 30f, Palette.TEAL, true))
                addView(ui.text("  in range " + Format.value(Stats.LOW, m) + "–" + Format.value(Stats.HIGH, m), 13f, Palette.MUTED))
            })
            addView(ui.text("Below ${Format.value(Stats.LOW, m)}: ${ui.percent(r.low + r.veryLow)} (below ${Format.value(Stats.VERY_LOW, m)}: ${ui.percent(r.veryLow)})   ·   " +
                "Above ${Format.value(Stats.HIGH, m)}: ${ui.percent(r.high + r.veryHigh)} (above ${Format.value(Stats.VERY_HIGH, m)}: ${ui.percent(r.veryHigh)})", 12f, Palette.MUTED))
        })
        fun small(title: String, value: String, note: String) = ui.card().apply {
            addView(ui.heading(title)); addView(ui.text(value, 22f, Palette.TEXT, true)); addView(ui.text(note, 11f, Palette.FAINT))
        }
        stats.addView(ui.row().apply {
            addView(ui.weighted(small("Average", Format.value(Math.round(r.mean).toInt(), m), Format.unit(m))))
            addView(ui.weighted(small("GMI", "%.1f%%".format(java.util.Locale.ROOT, r.gmi), "A1c estimate"), 1f, 10))
            addView(ui.weighted(small("Lows", if (r.lowsPerWeek < 0.05) "0" else "%.1f".format(java.util.Locale.ROOT, r.lowsPerWeek), "a week, 15 min+"), 1f, 10))
        })
        val short = r.days < days - 0.5
        stats.addView(ui.text("Readings cover ${ui.percent(r.coverage)} of the $days days" + (if (short) "; only " + "%.1f".format(java.util.Locale.ROOT, r.days) + " days are saved so far." else ".") +
            " GMI estimates A1c from the average; it can differ from a lab A1c.", 12f, Palette.FAINT).apply { setPadding(0, ui.dp(8), 0, 0) })
    }

    private fun showPattern(bins: List<Stats.Bin?>, days: Int, r: Stats.Range?) {
        patternTitle.text = "DAILY PATTERN · $days DAYS"
        val m = mmol
        pattern.drawer = { canvas, w, h, d, _ -> Charts.pattern(canvas, w, h, d, bins, m) { ui.clock(it) } }
        patternNote.text = if (bins.count { it != null } < 8) "Needs a few days of readings."
            else "Line: the middle reading at each time of day. Bands: where half, and most, of the days fell. Shows when the day usually runs high or low."
        patternNote.setPadding(0, ui.dp(6), 0, 0)
        if (r == null) patternNote.text = "Needs a few days of readings."
    }
}

/** Insulin on board as the site reports it, its recent history (saved on this phone), and the pump data age. */
class InsulinScreen(a: Activity, worker: Executor) : Screen(a, worker) {
    private val value = ui.text("—", 52f, Palette.INSULIN, true).apply { includeFontPadding = false }
    private val sub = ui.text("", 13f, Palette.MUTED)
    private val hours = listOf(6, 12, 24, 72)
    private var span = 2
    private val chart = ChartView(a, 210)
    private val note = ui.text("", 12f, Palette.FAINT)
    private val pump = ui.text("", 14f, Palette.TEXT)
    private val pumpNote = ui.text("", 12f, Palette.FAINT)
    private val shareCard = ui.card().apply { addView(ui.text("Insulin on board needs a Gluroo or Nightscout source with pump data. Dexcom Share carries glucose only.", 14f, Palette.MUTED)) }
    private val content = ui.column()
    private var samples: List<Pair<Long, Double>> = emptyList()

    init {
        body.addView(ui.text("Insulin on board", 13f, Palette.MUTED, true))
        body.addView(ui.row().apply { addView(value); addView(ui.text("  u", 20f, Palette.MUTED)) })
        body.addView(sub)
        body.addView(shareCard)
        content.addView(ui.segment(hours.map { if (it < 48) "$it h" else "${it / 24} d" }, span) { span = it; draw() })
        content.addView(chart)
        content.addView(note.apply { setPadding(0, ui.dp(6), 0, 0) })
        content.addView(ui.card().apply { addView(ui.heading("Pump data")); addView(pump.apply { setPadding(0, ui.dp(4), 0, 0) }); addView(pumpNote) })
        body.addView(content)
        body.addView(ui.text("The pump screen is the authoritative insulin on board. N8 shows the site's figure and gives no dosing advice.", 12f, Palette.FAINT).apply { setPadding(0, ui.dp(14), 0, ui.dp(8)) })
    }

    override fun refresh() {
        val share = Share.isShare(Store.server(a))
        shareCard.visibility = if (share) View.VISIBLE else View.GONE
        content.visibility = if (share) View.GONE else View.VISIBLE
        val now = System.currentTimeMillis()
        val s = Store.loadSnapshot(a)
        value.text = if (!share && s.iobShowable(now)) Format.iob(s.iob!!) else "—"
        sub.text = when {
            share -> "Not available with Dexcom Share"
            s.iob != null && s.iobTime > 0 -> "From the site, " + Format.age(now - s.iobTime) + (if (!s.iobShowable(now)) " · too old to show" else "")
            else -> "Not reported yet"
        }
        val pumpTime = Store.pumpTime(a)
        val minutes = Store.pumpAlertMinutes(a)
        pump.text = if (pumpTime == null) "No pump record seen yet" else "Newest pump record about " + Format.age(now - pumpTime)
        pumpNote.text = (if (minutes > 0) "Pump data late notice: after about ${minutes + PumpAlert.APPROX_EXTRA} minutes" + (if (Store.pumpAlertAtNight(a)) ", day and night." else ", held overnight.") else "Pump data late notice is off.") +
            " Insulin on board is only as current as the pump data on the site; if it is old, recent doses may be missing. Settings changes the notice."
        pumpNote.setPadding(0, ui.dp(4), 0, 0)
        if (share) return
        worker.execute {
            val log = Store.iobLog(a)
            val list = log.since(now - 4 * 86_400_000L)
            val oldest = log.oldest()
            later { samples = list; draw(); note.text = if (oldest == null) "History starts now: N8 saves the site's figure on this phone about every 10 minutes while the screen is on." else "Saved on this phone since ${ui.date(oldest)}, about every 10 minutes while the screen is on; gaps are times the screen was off." }
        }
    }

    private fun draw() {
        val now = System.currentTimeMillis()
        val h = hours[span]
        val from = now - h * 3_600_000L
        val label: (Long) -> String = if (h > 24) { t -> ui.day(t) + " " + ui.time(t) } else { t -> ui.time(t) }
        chart.timeAt = { x, w -> from + ((x - 30 * ui.d) / (w - 36 * ui.d) * (now - from)).toLong() }
        val list = samples
        chart.drawer = { canvas, w, hh, d, scrub -> Charts.iob(canvas, w, hh, d, list, from, now, { t -> if (scrub != null || h <= 24) ui.time(t) else ui.day(t) }, scrub) }
    }
}

/** How the estimate has done on the readings saved on this phone, at each horizon, against assuming no change. */
class EstimateScreen(a: Activity, worker: Executor) : Screen(a, worker) {
    private val current = ui.text("", 22f, Palette.TEXT, true)
    private val model = ui.text("", 13f, Palette.MUTED)
    private val table = ui.column()
    private val note = ui.text("", 12f, Palette.FAINT)
    private var busy = false
    private var scoredAt = 0L

    init {
        body.addView(ui.text("Estimate", 13f, Palette.MUTED, true))
        body.addView(current)
        body.addView(model)
        body.addView(ui.card().apply { addView(ui.heading("Last 7 days, on readings saved here")); addView(table) })
        body.addView(note.apply { setPadding(0, ui.dp(10), 0, 0) })
        body.addView(ui.text("Low and high notices do not depend on these scores. The estimate is a guide, not a reading.", 12f, Palette.FAINT).apply { setPadding(0, ui.dp(14), 0, ui.dp(8)) })
    }

    override fun refresh() {
        val s = Store.loadSnapshot(a)
        val r = s.reading
        val chosen = Store.estimateMinutes(a)
        val now = System.currentTimeMillis()
        current.text = if (r == null || now - r.time >= Snapshot.STALE_MS) "No current estimate" else Format.estimate(r, mmol, chosen) ?: "No current estimate"
        val fitted = Store.fitted(a)
        val date = fitted?.fittedMillis()
        model.text = if (fitted == null) "In use: the built-in damped trend. Settings can fit it to this person's readings."
            else "In use: fitted" + (if (date != null) " on " + ui.date(date) else "") + " to ${Math.round(fitted.days)} days."
        note.text = "Miss: average distance between the estimate and the reading actually taken that many minutes later. No change: the same for simply assuming the reading stays put; the estimate should beat it. In range: how often the reading fell inside the estimate's range." +
            if (fitted != null) " The fit may have used some of these days, so these scores can read a little better than live use." else ""
        if (busy || now - scoredAt < 5 * 60_000L) return
        busy = true
        val m = mmol
        worker.execute {
            val readings = try { Store.history(a).since(now - 7 * 86_400_000L) } catch (e: Exception) { emptyList() }
            val results = Reading.ESTIMATE_CHOICES.map { h -> h to try { Stats.accuracy(readings, h, fitted) } catch (e: Exception) { null } }
            later {
                busy = false; scoredAt = System.currentTimeMillis()
                table.removeAllViews()
                if (results.all { it.second == null }) { table.addView(ui.text("Not enough saved readings yet; scores appear after a few hours.", 13f, Palette.MUTED).apply { setPadding(0, ui.dp(6), 0, 0) }); return@later }
                fun row(cells: List<String>, color: Int, bold: Boolean) = ui.row().apply {
                    setPadding(0, ui.dp(6), 0, 0)
                    cells.forEachIndexed { i, cell -> addView(ui.weighted(ui.text(cell, 14f, color, bold).apply { gravity = if (i == 0) Gravity.START else Gravity.END }, if (i == 0) 1.1f else 1f)) }
                }
                table.addView(row(listOf("Ahead", "Miss", "No change", "In range"), Palette.MUTED, false))
                for ((h, acc) in results) {
                    if (acc == null) continue
                    fun num(x: Double) = if (m) "%.1f".format(java.util.Locale.ROOT, x / Format.MMOL) else "%.1f".format(java.util.Locale.ROOT, x)
                    table.addView(row(listOf("$h min", num(acc.miss), num(acc.noChangeMiss), ui.percent(acc.inRange)), if (h == chosen) Palette.TEAL else Palette.TEXT, h == chosen))
                }
                table.addView(ui.text("Units: " + Format.unit(m) + ". Highlighted: the horizon the widget shows. ${results.firstOrNull { it.second != null }?.second?.count ?: 0} readings scored.", 11f, Palette.FAINT).apply { setPadding(0, ui.dp(8), 0, 0) })
            }
        }
    }
}

/** Fills a screen header from the saved snapshot. */
fun showHeader(a: Activity, h: Screen.Header) {
    val s = Store.loadSnapshot(a)
    val r = s.reading
    val now = System.currentTimeMillis()
    val m = Store.mmol(a)
    if (r == null) { h.value.text = "—"; h.arrow.text = ""; h.sub.text = s.status; h.status.visibility = View.GONE; return }
    val stale = now - r.time >= Snapshot.STALE_MS
    h.value.text = Format.value(r.mgdl, m)
    h.value.setTextColor(if (stale) Palette.AMBER else Palette.TEXT)
    h.arrow.text = r.arrow
    h.arrow.setTextColor(if (stale) Palette.AMBER else Palette.forValue(r.mgdl.toDouble()))
    val parts = arrayListOf(Format.unit(m))
    if (!stale) Format.delta(r, m)?.let { parts.add(it) }
    parts.add(Format.age(now - r.time) + if (stale) " · STALE" else "")
    if (s.iobShowable(now)) parts.add("IOB " + Format.iob(s.iob!!) + " u")
    h.sub.text = parts.joinToString("  ·  ")
    val notice = if (stale || s.error) null else Format.threshold(r, m)
    val line = notice ?: if (s.error) s.status else null
    h.status.text = line ?: ""
    h.status.setTextColor(if (notice != null) Palette.AMBER else Palette.CORAL)
    h.status.visibility = if (line == null) View.GONE else View.VISIBLE
}
