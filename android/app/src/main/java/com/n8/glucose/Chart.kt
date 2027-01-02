package com.n8.glucose

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.DashPathEffect
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.Shader
import android.view.MotionEvent
import android.view.View

/** The Calm Night palette, shared by the app, the widget and the charts. */
object Palette {
    val BG = Color.rgb(11, 18, 32)
    val CARD = Color.rgb(18, 29, 49)
    val CARD_HI = Color.rgb(24, 38, 62)
    val TEXT = Color.rgb(226, 232, 240)
    val MUTED = Color.rgb(148, 163, 184)
    val FAINT = Color.rgb(100, 116, 139)
    val TEAL = Color.rgb(103, 232, 204)
    val AMBER = Color.rgb(255, 205, 112)
    val ORANGE = Color.rgb(245, 158, 11)
    val CORAL = Color.rgb(255, 153, 143)
    val DEEP_CORAL = Color.rgb(239, 98, 88)
    val INSULIN = Color.rgb(147, 197, 253)

    /** Range color for a glucose value. */
    fun forValue(mgdl: Double) = when {
        mgdl < Stats.LOW -> CORAL
        mgdl > Stats.VERY_HIGH -> ORANGE
        mgdl > Stats.HIGH -> AMBER
        else -> TEAL
    }

    fun alpha(color: Int, a: Float) = Color.argb((a * 255).toInt().coerceIn(0, 255), Color.red(color), Color.green(color), Color.blue(color))
}

/** Draws the charts with plain Canvas calls (no chart library). d: pixels per dp. */
object Charts {
    private const val GAP_MS = 15 * 60_000L

    class Frame(val left: Float, val top: Float, val right: Float, val bottom: Float) {
        val width get() = right - left
        val height get() = bottom - top
    }

    private fun paint(color: Int, stroke: Float = 0f) = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        this.color = color
        if (stroke > 0) { style = Paint.Style.STROKE; strokeWidth = stroke; strokeCap = Paint.Cap.ROUND; strokeJoin = Paint.Join.ROUND }
    }

    private fun label(canvas: Canvas, text: String, x: Float, y: Float, d: Float, color: Int = Palette.FAINT, align: Paint.Align = Paint.Align.LEFT, size: Float = 10f) {
        canvas.drawText(text, x, y, paint(color).apply { textSize = size * d; textAlign = align })
    }

    /** Glucose scale: 40 to at least 300 mg/dL, more when the readings go higher (CGM tops out at 400). */
    fun glucoseTop(readings: List<Reading>) = maxOf(300.0, minOf(400.0, (readings.maxOfOrNull { it.mgdl } ?: 0) + 20.0))

    /**
     * Glucose line from..to, colored by range per segment, with the 70-180 band; breaks across gaps over 15 minutes.
     * axes: time and value labels (app); without them it is the widget's sparkline. scrub: time under the finger, or null.
     */
    fun glucose(canvas: Canvas, w: Float, h: Float, d: Float, oldestFirst: List<Reading>, from: Long, to: Long, mmol: Boolean,
                axes: Boolean, timeLabel: (Long) -> String = { "" }, scrub: Long? = null, estimate: Reading? = null) {
        val f = if (axes) Frame(30 * d, 8 * d, w - 6 * d, h - 18 * d) else Frame(2 * d, 3 * d, w - 6 * d, h - 3 * d)
        val visible = oldestFirst.filter { it.time in from..to }
        val bottom = 40.0; val top = glucoseTop(visible)
        fun x(t: Long) = f.left + f.width * ((t - from).toFloat() / (to - from).toFloat())
        fun y(g: Double) = f.bottom - f.height * ((g.coerceIn(bottom, top) - bottom) / (top - bottom)).toFloat()
        // Band and threshold lines.
        canvas.drawRect(f.left, y(Stats.HIGH.toDouble()), f.right, y(Stats.LOW.toDouble()), paint(Palette.alpha(Palette.TEAL, 0.08f)))
        val dash = DashPathEffect(floatArrayOf(4 * d, 5 * d), 0f)
        canvas.drawLine(f.left, y(Stats.LOW.toDouble()), f.right, y(Stats.LOW.toDouble()), paint(Palette.alpha(Palette.CORAL, 0.55f), 1 * d).apply { pathEffect = dash })
        canvas.drawLine(f.left, y(Stats.HIGH.toDouble()), f.right, y(Stats.HIGH.toDouble()), paint(Palette.alpha(Palette.AMBER, 0.55f), 1 * d).apply { pathEffect = dash })
        if (axes) {
            for (g in listOf(Stats.LOW, Stats.HIGH, 300)) if (g < top) label(canvas, Format.value(g, mmol), f.left - 4 * d, y(g.toDouble()) + 3.5f * d, d, align = Paint.Align.RIGHT)
            val span = to - from
            val step = when { span <= 3 * 3_600_000L -> 3_600_000L; span <= 6 * 3_600_000L -> 2 * 3_600_000L; span <= 12 * 3_600_000L -> 3 * 3_600_000L; span <= 24 * 3_600_000L -> 6 * 3_600_000L; else -> 86_400_000L }
            val zone = java.time.ZoneId.systemDefault()
            var t = java.time.Instant.ofEpochMilli(from).atZone(zone).truncatedTo(java.time.temporal.ChronoUnit.HOURS)
            if (step >= 86_400_000L) t = t.toLocalDate().atStartOfDay(zone)
            while (t.toInstant().toEpochMilli() <= to) {
                val ms = t.toInstant().toEpochMilli()
                val hourOk = step >= 86_400_000L || (t.hour * 3_600_000L) % step == 0L
                if (ms >= from && hourOk) {
                    canvas.drawLine(x(ms), f.top, x(ms), f.bottom, paint(Palette.alpha(Palette.TEXT, 0.05f), 1 * d))
                    label(canvas, timeLabel(ms), x(ms), h - 4 * d, d, align = Paint.Align.CENTER)
                }
                t = if (step >= 86_400_000L) t.plusDays(1) else t.plusHours(1)
            }
        }
        // Line: one segment per pair, colored by the later reading's range.
        val stroke = (if (axes) 2.5f else 2.6f) * d
        for (i in 1 until visible.size) {
            val a = visible[i - 1]; val b = visible[i]
            if (b.time - a.time > GAP_MS) continue
            canvas.drawLine(x(a.time), y(a.mgdl.toDouble()), x(b.time), y(b.mgdl.toDouble()), paint(Palette.forValue(b.mgdl.toDouble()), stroke))
        }
        // Readings with no neighbour within 15 minutes would not show as a line: draw them as dots.
        for (i in visible.indices) {
            val r = visible[i]
            val alone = (i == 0 || r.time - visible[i - 1].time > GAP_MS) && (i == visible.size - 1 || visible[i + 1].time - r.time > GAP_MS)
            if (alone) canvas.drawCircle(x(r.time), y(r.mgdl.toDouble()), stroke, paint(Palette.forValue(r.mgdl.toDouble())))
        }
        val last = visible.lastOrNull()
        if (last != null && to - last.time < GAP_MS) {
            // The estimate, dashed, from the newest reading.
            val est = estimate?.takeIf { it.time == last.time }?.let { e -> e.forecast?.let { e.time + Reading.FORECAST_MINUTES * 60_000L to it } }
            if (est != null && est.first <= to + 60_000L)
                canvas.drawLine(x(last.time), y(last.mgdl.toDouble()), x(est.first), y(est.second), paint(Palette.alpha(Palette.forValue(est.second), 0.6f), 2 * d).apply { pathEffect = DashPathEffect(floatArrayOf(3 * d, 4 * d), 0f) })
            canvas.drawCircle(x(last.time), y(last.mgdl.toDouble()), 3.6f * d, paint(Color.WHITE))
        }
        if (scrub != null && visible.isNotEmpty()) {
            val near = visible.minByOrNull { kotlin.math.abs(it.time - scrub) }!!
            if (kotlin.math.abs(near.time - scrub) <= 10 * 60_000L) {
                val px = x(near.time); val py = y(near.mgdl.toDouble())
                canvas.drawLine(px, f.top, px, f.bottom, paint(Palette.alpha(Palette.TEXT, 0.35f), 1 * d))
                canvas.drawCircle(px, py, 5 * d, paint(Color.WHITE))
                tooltip(canvas, timeLabel(near.time) + " · " + Format.value(near.mgdl, mmol), px, f, d)
            }
        }
    }

    private fun tooltip(canvas: Canvas, text: String, px: Float, f: Frame, d: Float) {
        val p = paint(Palette.TEXT).apply { textSize = 12 * d; textAlign = Paint.Align.CENTER }
        val tw = p.measureText(text) + 16 * d
        val cx = px.coerceIn(f.left + tw / 2, f.right - tw / 2)
        canvas.drawRoundRect(RectF(cx - tw / 2, f.top, cx + tw / 2, f.top + 24 * d), 8 * d, 8 * d, paint(Color.rgb(30, 41, 59)))
        canvas.drawText(text, cx, f.top + 16.5f * d, p)
    }

    /** Daily pattern: 10-90% band, 25-75% band and median by time of day (00:00-24:00). */
    fun pattern(canvas: Canvas, w: Float, h: Float, d: Float, bins: List<Stats.Bin?>, mmol: Boolean, timeLabel: (Int) -> String) {
        val f = Frame(30 * d, 8 * d, w - 6 * d, h - 18 * d)
        val top = maxOf(300.0, minOf(400.0, (bins.filterNotNull().maxOfOrNull { it.p90 } ?: 0.0) + 20)); val bottom = 40.0
        fun x(minute: Int) = f.left + f.width * (minute / 1440f)
        fun y(g: Double) = f.bottom - f.height * ((g.coerceIn(bottom, top) - bottom) / (top - bottom)).toFloat()
        canvas.drawRect(f.left, y(Stats.HIGH.toDouble()), f.right, y(Stats.LOW.toDouble()), paint(Palette.alpha(Palette.TEAL, 0.06f)))
        val dash = DashPathEffect(floatArrayOf(4 * d, 5 * d), 0f)
        canvas.drawLine(f.left, y(Stats.LOW.toDouble()), f.right, y(Stats.LOW.toDouble()), paint(Palette.alpha(Palette.CORAL, 0.55f), 1 * d).apply { pathEffect = dash })
        canvas.drawLine(f.left, y(Stats.HIGH.toDouble()), f.right, y(Stats.HIGH.toDouble()), paint(Palette.alpha(Palette.AMBER, 0.55f), 1 * d).apply { pathEffect = dash })
        for (g in listOf(Stats.LOW, Stats.HIGH, 300)) if (g < top) label(canvas, Format.value(g, mmol), f.left - 4 * d, y(g.toDouble()) + 3.5f * d, d, align = Paint.Align.RIGHT)
        for (hour in 0..24 step 6) label(canvas, timeLabel(hour * 60), x(hour * 60), h - 4 * d, d, align = if (hour == 0) Paint.Align.LEFT else if (hour == 24) Paint.Align.RIGHT else Paint.Align.CENTER)
        // Bands, drawn per run of filled slots.
        fun band(lo: (Stats.Bin) -> Double, hi: (Stats.Bin) -> Double, color: Int) {
            var run = ArrayList<Stats.Bin>()
            fun flush() {
                if (run.size >= 2) {
                    val path = Path()
                    run.forEachIndexed { i, b -> if (i == 0) path.moveTo(x(b.minute), y(hi(b))) else path.lineTo(x(b.minute), y(hi(b))) }
                    for (b in run.reversed()) path.lineTo(x(b.minute), y(lo(b)))
                    path.close(); canvas.drawPath(path, paint(color))
                }
                run = ArrayList()
            }
            for (b in bins) if (b == null) flush() else run.add(b)
            flush()
        }
        band({ it.p10 }, { it.p90 }, Palette.alpha(Palette.TEAL, 0.10f))
        band({ it.p25 }, { it.p75 }, Palette.alpha(Palette.TEAL, 0.20f))
        for (i in 1 until bins.size) {
            val a = bins[i - 1] ?: continue; val b = bins[i] ?: continue
            canvas.drawLine(x(a.minute), y(a.p50), x(b.minute), y(b.p50), paint(Palette.forValue(b.p50), 2.5f * d))
        }
    }

    /** Insulin on board from..to: line with a soft fill; breaks across gaps over 25 minutes. */
    fun iob(canvas: Canvas, w: Float, h: Float, d: Float, samples: List<Pair<Long, Double>>, from: Long, to: Long, timeLabel: (Long) -> String, scrub: Long?) {
        val f = Frame(30 * d, 8 * d, w - 6 * d, h - 18 * d)
        val visible = samples.filter { it.first in from..to }
        val top = maxOf(1.0, (visible.maxOfOrNull { it.second } ?: 0.0) * 1.15)
        val bottom = minOf(0.0, visible.minOfOrNull { it.second } ?: 0.0)
        fun x(t: Long) = f.left + f.width * ((t - from).toFloat() / (to - from).toFloat())
        fun y(u: Double) = f.bottom - f.height * ((u - bottom) / (top - bottom)).toFloat()
        val stepU = if (top <= 2) 0.5 else if (top <= 5) 1.0 else 2.0
        var u = 0.0
        while (u <= top) {
            canvas.drawLine(f.left, y(u), f.right, y(u), paint(Palette.alpha(Palette.TEXT, 0.06f), 1 * d))
            label(canvas, (if (stepU < 1) "%.1f" else "%.0f").format(java.util.Locale.ROOT, u), f.left - 4 * d, y(u) + 3.5f * d, d, align = Paint.Align.RIGHT)
            u += stepU
        }
        val span = to - from
        val stepH = when { span <= 6 * 3_600_000L -> 2; span <= 12 * 3_600_000L -> 3; span <= 24 * 3_600_000L -> 6; else -> 24 }
        val zone = java.time.ZoneId.systemDefault()
        var t = java.time.Instant.ofEpochMilli(from).atZone(zone).truncatedTo(java.time.temporal.ChronoUnit.HOURS)
        while (t.toInstant().toEpochMilli() <= to) {
            val ms = t.toInstant().toEpochMilli()
            if (ms >= from && t.hour % stepH == 0) label(canvas, timeLabel(ms), x(ms), h - 4 * d, d, align = Paint.Align.CENTER)
            t = t.plusHours(1)
        }
        val line = paint(Palette.INSULIN, 2.5f * d)
        var run = ArrayList<Pair<Long, Double>>()
        fun flush() {
            if (run.size >= 2) {
                val path = Path(); val fill = Path()
                run.forEachIndexed { i, s -> if (i == 0) { path.moveTo(x(s.first), y(s.second)); fill.moveTo(x(s.first), y(0.0)); fill.lineTo(x(s.first), y(s.second)) } else { path.lineTo(x(s.first), y(s.second)); fill.lineTo(x(s.first), y(s.second)) } }
                fill.lineTo(x(run.last().first), y(0.0)); fill.close()
                canvas.drawPath(fill, paint(Palette.INSULIN).apply { shader = LinearGradient(0f, f.top, 0f, f.bottom, Palette.alpha(Palette.INSULIN, 0.30f), Palette.alpha(Palette.INSULIN, 0f), Shader.TileMode.CLAMP) })
                canvas.drawPath(path, line)
            } else if (run.size == 1) canvas.drawCircle(x(run[0].first), y(run[0].second), 2.5f * d, paint(Palette.INSULIN))
            run = ArrayList()
        }
        for (s in visible) { if (run.isNotEmpty() && s.first - run.last().first > 25 * 60_000L) flush(); run.add(s) }
        flush()
        if (scrub != null && visible.isNotEmpty()) {
            val near = visible.minByOrNull { kotlin.math.abs(it.first - scrub) }!!
            if (kotlin.math.abs(near.first - scrub) <= 20 * 60_000L) {
                val px = x(near.first)
                canvas.drawLine(px, f.top, px, f.bottom, paint(Palette.alpha(Palette.TEXT, 0.35f), 1 * d))
                canvas.drawCircle(px, y(near.second), 5 * d, paint(Color.WHITE))
                tooltip(canvas, timeLabel(near.first) + " · " + Format.iob(near.second) + " u", px, f, d)
            }
        }
    }

    /** The widget's sparkline as a bitmap (RemoteViews cannot draw). widthPx x heightPx, d pixels per dp. */
    fun sparkline(readings: List<Reading>, hours: Int, widthPx: Int, heightPx: Int, d: Float, now: Long, estimate: Reading?): Bitmap {
        val bitmap = Bitmap.createBitmap(widthPx, heightPx, Bitmap.Config.ARGB_8888)
        val to = now + Reading.FORECAST_MINUTES * 60_000L
        glucose(Canvas(bitmap), widthPx.toFloat(), heightPx.toFloat(), d, readings, to - hours * 3_600_000L, to, false, false, estimate = estimate)
        return bitmap
    }
}

/** A chart in the app that shows the value under the finger. */
class ChartView(context: Context, private val heightDp: Int) : View(context) {
    private val d = resources.displayMetrics.density
    var drawer: ((Canvas, Float, Float, Float, Long?) -> Unit)? = null
        set(value) { field = value; invalidate() }
    /** Maps an x position to a time for scrubbing; null disables scrubbing. */
    var timeAt: ((Float, Float) -> Long)? = null
    private var scrub: Long? = null

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        setMeasuredDimension(MeasureSpec.getSize(widthMeasureSpec), (heightDp * d).toInt())
    }

    override fun onDraw(canvas: Canvas) { drawer?.invoke(canvas, width.toFloat(), height.toFloat(), d, scrub) }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        val map = timeAt ?: return false
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN, MotionEvent.ACTION_MOVE -> { parent?.requestDisallowInterceptTouchEvent(true); scrub = map(event.x, width.toFloat()); invalidate() }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> { parent?.requestDisallowInterceptTouchEvent(false); scrub = null; invalidate(); if (event.actionMasked == MotionEvent.ACTION_UP) performClick() }
        }
        return true
    }

    override fun performClick(): Boolean { super.performClick(); return true }
}
