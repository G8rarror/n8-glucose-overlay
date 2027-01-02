package com.n8.glucose

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.util.SizeF
import android.util.TypedValue
import android.view.View
import android.widget.RemoteViews

/**
 * The home-screen widget, in three sizes picked from how big it is: small (reading and arrow), medium (today's layout) and large
 * (adds a 3-hour graph). Each part opens its own screen: the reading the Glucose screen, IOB the Insulin screen, the estimate
 * the Estimate screen, and the age or status the Settings screen.
 */
class GlucoseWidget : AppWidgetProvider() {
    companion object {
        private val TEAL = Palette.TEAL
        private val AMBER = Palette.AMBER
        private val RED = Palette.CORAL
        private val MUTED = Color.rgb(159, 179, 200)
        private enum class Size { SMALL, MEDIUM, LARGE }
        /** Graph bitmap size: roughly a 4x2-cell widget's graph area, stretched to fit; small enough (~430 KB) for a widget update. */
        private const val GRAPH_W = 600
        private const val GRAPH_H = 180

        fun updateAll(c: Context, s: Snapshot) {
            val manager = AppWidgetManager.getInstance(c)
            val ids = manager.getAppWidgetIds(ComponentName(c, GlucoseWidget::class.java))
            if (ids.isEmpty()) return
            if (Build.VERSION.SDK_INT >= 31) manager.updateAppWidget(ids, views(c, s))
            else for (id in ids) manager.updateAppWidget(id, views(c, s, manager.getAppWidgetOptions(id)))
        }

        /** Android 12+: one RemoteViews per size; the launcher shows the largest that fits. */
        fun views(c: Context, s: Snapshot): RemoteViews {
            if (Build.VERSION.SDK_INT < 31) return build(c, s, Size.MEDIUM)
            val graph = graphFor(c, s)
            return RemoteViews(mapOf(
                SizeF(100f, 40f) to build(c, s, Size.SMALL),
                SizeF(220f, 100f) to build(c, s, Size.MEDIUM),
                SizeF(220f, 165f) to build(c, s, Size.LARGE, graph)))
        }

        /** Before Android 12: picks the size from the widget's current bounds (portrait: min width, max height). */
        private fun views(c: Context, s: Snapshot, options: Bundle?): RemoteViews {
            val w = options?.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_WIDTH) ?: 0
            val h = options?.getInt(AppWidgetManager.OPTION_APPWIDGET_MAX_HEIGHT) ?: 0
            val size = when { w in 1 until 220 || h in 1 until 100 -> Size.SMALL; h >= 165 -> Size.LARGE; else -> Size.MEDIUM }
            return build(c, s, size, if (size == Size.LARGE) graphFor(c, s) else null)
        }

        /** The medium layout alone, for the appearance screen's preview. */
        fun preview(c: Context, s: Snapshot, large: Boolean) = build(c, s, if (large) Size.LARGE else Size.MEDIUM, if (large) graphFor(c, s) else null)

        private fun graphFor(c: Context, s: Snapshot): android.graphics.Bitmap? {
            if (!Store.widgetLook(c).graph) return null
            val now = System.currentTimeMillis()
            val readings = try { Store.history(c).since(now - 3 * 3_600_000L - 60_000L) } catch (e: Exception) { emptyList() }
            if (readings.isEmpty()) return null
            return try { Charts.sparkline(readings, 3, GRAPH_W, GRAPH_H, GRAPH_W / 300f, now, s.reading) } catch (e: Exception) { null }
        }

        private fun open(c: Context, tab: String): PendingIntent {
            val intent = Intent(c, MainActivity::class.java).putExtra(MainActivity.EXTRA_TAB, tab)
                .setAction("com.n8.glucose.OPEN_$tab").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            return PendingIntent.getActivity(c, tab.hashCode(), intent, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        }

        private fun build(c: Context, s: Snapshot, size: Size, graph: android.graphics.Bitmap? = null): RemoteViews {
            val now = System.currentTimeMillis()
            val mmol = Store.mmol(c)
            val look = Store.widgetLook(c)
            val v = RemoteViews(c.packageName, if (size == Size.SMALL) R.layout.widget_small else R.layout.widget)
            v.setInt(R.id.bg, "setImageAlpha", (look.opacity * 255 / 100).coerceIn(0, 255))
            fun text(id: Int, sp: Float) = v.setTextViewTextSize(id, TypedValue.COMPLEX_UNIT_SP, sp * look.scale)
            val glucose = open(c, MainActivity.TAB_GLUCOSE)
            v.setOnClickPendingIntent(R.id.root, glucose)
            v.setOnClickPendingIntent(R.id.value, glucose)
            v.setOnClickPendingIntent(R.id.arrow, glucose)
            val r = s.reading
            val stale = r != null && now - r.time >= Snapshot.STALE_MS
            val accent = when { s.error -> RED; stale -> AMBER; r != null -> Palette.forValue(r.mgdl.toDouble()); else -> TEAL }
            v.setTextViewText(R.id.value, if (r == null) "—" else Format.value(r.mgdl, mmol))
            v.setTextColor(R.id.value, if (stale) AMBER else Color.WHITE)
            v.setTextViewText(R.id.arrow, r?.arrow ?: "?")
            v.setTextColor(R.id.arrow, accent)
            v.setTextViewText(R.id.age, if (r == null) "No reading yet" else Format.age(now - r.time) + if (stale) " · STALE" else "")
            v.setTextColor(R.id.age, if (stale || s.error) AMBER else MUTED)
            if (size == Size.SMALL) {
                text(R.id.value, 38f); text(R.id.arrow, 26f); text(R.id.age, 11f)
                return v
            }
            text(R.id.value, 48f); text(R.id.arrow, 32f); text(R.id.iob, 16f); text(R.id.age, 12f); text(R.id.delta, 12f); text(R.id.estimate, 12f); text(R.id.status, 11f)
            v.setOnClickPendingIntent(R.id.age, open(c, MainActivity.TAB_SETTINGS))
            v.setOnClickPendingIntent(R.id.badge, open(c, MainActivity.TAB_SETTINGS))
            v.setOnClickPendingIntent(R.id.status, open(c, MainActivity.TAB_SETTINGS))
            v.setOnClickPendingIntent(R.id.iob, open(c, MainActivity.TAB_INSULIN))
            v.setOnClickPendingIntent(R.id.details, open(c, MainActivity.TAB_ESTIMATE))
            v.setTextViewText(R.id.badge, when { stale -> "STALE"; s.error -> "OFFLINE"; r == null -> "WAITING"; else -> "CURRENT" })
            v.setTextColor(R.id.badge, when { s.error -> RED; stale -> AMBER; else -> TEAL })
            val share = Share.isShare(Store.server(c))
            v.setViewVisibility(R.id.iob, if (look.iob && !share) View.VISIBLE else View.GONE)
            v.setTextViewText(R.id.iob, if (s.iobShowable(now)) "IOB " + Format.iob(s.iob!!) + " u" else "IOB —")
            val delta = if (r == null || stale) null else Format.delta(r, mmol)
            v.setTextViewText(R.id.delta, Format.unit(mmol) + (if (look.change) delta?.let { "   $it" } ?: "" else ""))
            val estimate = if (r == null || stale || !look.estimate) null else Format.estimate(r, mmol, Store.estimateMinutes(c))
            v.setTextViewText(R.id.estimate, estimate ?: "")
            val threshold = if (r == null || stale || s.error) null else Format.threshold(r, mmol)
            val status = threshold ?: if (s.error || r == null) s.status else null
            v.setViewVisibility(R.id.status, if (status == null) View.GONE else View.VISIBLE)
            v.setTextViewText(R.id.status, status ?: "")
            v.setTextColor(R.id.status, if (threshold != null) AMBER else if (s.error) RED else MUTED)
            if (size == Size.LARGE && graph != null) {
                v.setImageViewBitmap(R.id.graph, graph)
                v.setViewVisibility(R.id.graph, View.VISIBLE)
                v.setOnClickPendingIntent(R.id.graph, glucose)
            } else v.setViewVisibility(R.id.graph, View.GONE)
            return v
        }
    }

    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) {
        updateAll(context, Store.loadSnapshot(context))
        if (Store.enabled(context)) GlucoseService.start(context)
    }

    override fun onAppWidgetOptionsChanged(context: Context, manager: AppWidgetManager, id: Int, options: Bundle?) {
        if (Build.VERSION.SDK_INT < 31) manager.updateAppWidget(id, views(context, Store.loadSnapshot(context), options))
    }
}

class BootReceiver : android.content.BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if ((intent.action == Intent.ACTION_BOOT_COMPLETED || intent.action == Intent.ACTION_MY_PACKAGE_REPLACED) && Store.enabled(context)) GlucoseService.start(context)
    }
}
