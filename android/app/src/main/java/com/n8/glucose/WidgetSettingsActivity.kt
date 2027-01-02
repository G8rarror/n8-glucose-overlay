package com.n8.glucose

import android.app.Activity
import android.appwidget.AppWidgetManager
import android.content.Intent
import android.os.Bundle
import android.view.View
import android.widget.CheckBox
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.SeekBar

/**
 * Widget appearance, with a live preview: background opacity, text size, which rows show, and the graph in the large size.
 * Also the widget's configuration screen when it is placed (optional on Android 12+) or reconfigured.
 */
class WidgetSettingsActivity : Activity() {
    private lateinit var ui: Ui
    private lateinit var previews: LinearLayout

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ui = Ui(this)
        window.statusBarColor = Palette.BG; window.navigationBarColor = Palette.BG
        // Placing the widget succeeds even if this screen is left with Back.
        val id = intent?.extras?.getInt(AppWidgetManager.EXTRA_APPWIDGET_ID, AppWidgetManager.INVALID_APPWIDGET_ID) ?: AppWidgetManager.INVALID_APPWIDGET_ID
        if (id != AppWidgetManager.INVALID_APPWIDGET_ID) setResult(RESULT_OK, Intent().putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, id))
        val body = ui.column(16)
        body.addView(ui.text("Widget appearance", 22f, Palette.TEXT, true))
        body.addView(ui.text("Applies to every N8 widget. Drag a widget's edges to resize it: small shows the reading, medium adds insulin on board and the estimate, large adds a 3-hour graph. Tap a part of the widget to open its history.", 13f, Palette.MUTED).apply { setPadding(0, ui.dp(4), 0, ui.dp(6)) })
        previews = ui.column()
        body.addView(previews)
        var look = Store.widgetLook(this)
        fun save(next: WidgetLook) { look = next; Store.saveWidgetLook(this, next); GlucoseWidget.updateAll(this, Store.loadSnapshot(this)); showPreviews() }

        body.addView(ui.card().apply {
            addView(ui.heading("Background"))
            val label = ui.text("${look.opacity}%", 13f, Palette.MUTED)
            addView(SeekBar(this@WidgetSettingsActivity).apply {
                max = 100; progress = look.opacity
                setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                    override fun onProgressChanged(s: SeekBar?, p: Int, fromUser: Boolean) { label.text = "$p%" + if (p < 40) " · see-through; harder to read on bright wallpapers" else "" }
                    override fun onStartTrackingTouch(s: SeekBar?) { }
                    override fun onStopTrackingTouch(s: SeekBar?) { save(look.with(opacity = s?.progress ?: look.opacity)) }
                })
            })
            addView(label)
        })
        body.addView(ui.card().apply {
            addView(ui.heading("Text size"))
            addView(ui.segment(listOf("Small", "Medium", "Large"), look.text) { save(look.with(text = it)) })
        })
        body.addView(ui.card().apply {
            addView(ui.heading("Show"))
            fun box(label: String, on: Boolean, set: (Boolean) -> WidgetLook) = CheckBox(this@WidgetSettingsActivity).apply {
                text = label; isChecked = on; setTextColor(Palette.TEXT)
                setOnCheckedChangeListener { _, v -> save(set(v)) }
            }
            addView(box("Insulin on board (Gluroo or Nightscout)", look.iob) { look.with(iob = it) })
            addView(box("Change per 5 minutes", look.change) { look.with(change = it) })
            addView(box("Estimate", look.estimate) { look.with(estimate = it) })
            addView(box("Graph in the large size (last 3 hours)", look.graph) { look.with(graph = it) })
            addView(ui.text("Low and high notices always show.", 12f, Palette.FAINT))
        })
        body.addView(android.widget.Button(this).apply { text = "Done"; setOnClickListener { finish() } }.also { ui.styleButton(it, primary = true) })
        setContentView(ScrollView(this).apply { addView(body); setBackgroundColor(Palette.BG); fitsSystemWindows = true })
        showPreviews()
    }

    /** The real widget layouts, inflated here, so the preview is exactly what the home screen shows. */
    private fun showPreviews() {
        previews.removeAllViews()
        val s = Store.loadSnapshot(this)
        for ((large, heightDp) in listOf(false to 118, true to 190)) {
            val frame = FrameLayout(this).apply {
                layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, ui.dp(heightDp)).apply { topMargin = ui.dp(10) }
            }
            try {
                val v = GlucoseWidget.preview(this, s, large).apply(this, frame)
                frame.addView(v)
            } catch (e: Exception) { frame.addView(ui.text("Preview unavailable", 13f, Palette.MUTED)) }
            // A clear layer on top takes the taps, so the preview's links do nothing here.
            frame.addView(View(this).apply { isClickable = true; layoutParams = FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT) })
            previews.addView(frame)
        }
        previews.addView(View(this).apply { layoutParams = LinearLayout.LayoutParams(1, ui.dp(4)) })
    }
}
