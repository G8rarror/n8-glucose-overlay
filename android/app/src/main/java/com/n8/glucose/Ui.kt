package com.n8.glucose

import android.content.Context
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import java.time.Instant
import java.time.ZoneId

/** Small builders for the dark app screens (no AndroidX, no XML): text, cards, pill segments, range bar. */
class Ui(val c: Context) {
    val d = c.resources.displayMetrics.density
    fun dp(x: Number) = (x.toFloat() * d).toInt()

    fun text(s: CharSequence = "", size: Float = 14f, color: Int = Palette.TEXT, bold: Boolean = false) = TextView(c).apply {
        text = s; textSize = size; setTextColor(color)
        if (bold) typeface = Typeface.create("sans-serif-medium", Typeface.BOLD)
    }

    fun rounded(color: Int, radiusDp: Float) = GradientDrawable().apply { setColor(color); cornerRadius = radiusDp * d }

    fun column(padDp: Int = 0) = LinearLayout(c).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(padDp), dp(padDp), dp(padDp), dp(padDp)) }
    fun row() = LinearLayout(c).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }

    fun card(color: Int = Palette.CARD) = column().apply {
        background = rounded(color, 18f); setPadding(dp(14), dp(12), dp(14), dp(12))
        layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dp(10) }
    }

    /** Small upper-case card heading. */
    fun heading(s: String) = text(s.uppercase(), 11f, Palette.MUTED, true).apply { letterSpacing = 0.06f }

    /** Calm Night button look: rounded, sentence case; primary is filled teal, danger has coral text. Disabled text is faint. */
    fun styleButton(b: android.widget.Button, primary: Boolean = false, danger: Boolean = false) {
        val color = if (primary) Palette.BG else if (danger) Palette.CORAL else Palette.TEAL
        b.setTextColor(android.content.res.ColorStateList(arrayOf(intArrayOf(android.R.attr.state_enabled), intArrayOf()), intArrayOf(color, Palette.FAINT)))
        b.background = android.graphics.drawable.RippleDrawable(android.content.res.ColorStateList.valueOf(0x33FFFFFF),
            rounded(if (primary) Palette.TEAL else Palette.CARD_HI, 14f), null)
        b.isAllCaps = false; b.textSize = 15f; b.stateListAnimator = null; b.minHeight = dp(48)
        (b.layoutParams as? LinearLayout.LayoutParams ?: LinearLayout.LayoutParams(-1, -2)).let { lp ->
            lp.topMargin = dp(8); lp.bottomMargin = dp(2); b.layoutParams = lp
        }
    }

    fun weighted(v: View, weight: Float = 1f, marginStartDp: Int = 0) = v.apply {
        layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, weight).apply { marginStart = dp(marginStartDp) }
    }

    /** A row of pill buttons; the picked one is filled teal. */
    fun segment(labels: List<String>, selected: Int, onPick: (Int) -> Unit): LinearLayout {
        val row = row().apply { setPadding(0, dp(10), 0, dp(6)) }
        val pills = ArrayList<TextView>()
        fun paint(on: Int) = pills.forEachIndexed { i, p ->
            p.background = rounded(if (i == on) Palette.TEAL else Palette.CARD, 999f)
            p.setTextColor(if (i == on) android.graphics.Color.rgb(3, 43, 36) else Palette.MUTED)
            p.typeface = if (i == on) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        }
        labels.forEachIndexed { i, label ->
            val p = text(label, 13f).apply {
                gravity = Gravity.CENTER; setPadding(0, dp(7), 0, dp(7))
                setOnClickListener { paint(i); onPick(i) }
            }
            pills.add(p); row.addView(weighted(p, 1f, if (i == 0) 0 else 6))
        }
        paint(selected)
        return row
    }

    /** Stacked bar of fractions (left to right), with rounded ends. */
    fun bar(parts: List<Pair<Double, Int>>): LinearLayout {
        val bar = row().apply {
            background = rounded(Palette.CARD_HI, 999f); clipToOutline = true
            layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(14)).apply { topMargin = dp(8) }
        }
        for ((fraction, color) in parts) if (fraction > 0) bar.addView(View(c).apply {
            setBackgroundColor(color); layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.MATCH_PARENT, fraction.toFloat())
        })
        return bar
    }

    fun time(ms: Long): String = DateFormat.getTimeFormat(c).format(java.util.Date(ms))
    fun day(ms: Long): String = Instant.ofEpochMilli(ms).atZone(ZoneId.systemDefault()).let {
        it.dayOfWeek.getDisplayName(java.time.format.TextStyle.SHORT, java.util.Locale.getDefault())
    }
    fun date(ms: Long): String = java.text.DateFormat.getDateInstance(java.text.DateFormat.MEDIUM).format(java.util.Date(ms))
    /** Time of day for a minute after midnight, in the phone's 12/24-hour style. */
    fun clock(minute: Int): String {
        val h = (minute / 60) % 24
        return if (DateFormat.is24HourFormat(c)) "%02d:00".format(h) else when (h) { 0 -> "12 AM"; 12 -> "12 PM"; else -> if (h < 12) "$h AM" else "${h - 12} PM" }
    }
    fun percent(x: Double) = Math.round(x * 100).toString() + "%"
}
