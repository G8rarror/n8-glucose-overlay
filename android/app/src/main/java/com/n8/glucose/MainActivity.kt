package com.n8.glucose

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.text.InputType
import android.view.View
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.TextView
import java.util.concurrent.Executors

/** Setup screen: Nightscout or Gluroo URL and credential, units, start/stop, fit. Built in code to keep the app dependency-free. */
class MainActivity : Activity() {
    private lateinit var url: EditText
    private lateinit var token: EditText
    private lateinit var kind: RadioGroup
    private lateinit var source: Spinner
    private lateinit var sourceHelp: TextView
    private lateinit var urlLabel: TextView
    private lateinit var credentialLabel: TextView
    private var shownShare: Boolean? = null
    private var otherText = ""
    private lateinit var mmol: CheckBox
    private lateinit var status: TextView
    private lateinit var fitState: TextView
    private lateinit var fitButton: Button
    private lateinit var unfitButton: Button
    private val worker = Executors.newSingleThreadExecutor()
    private var fitting = false
    private lateinit var importButton: Button
    private lateinit var autoRefit: CheckBox
    private lateinit var pumpBox: LinearLayout
    companion object {
        const val EXTRA_TAB = "tab"
        const val TAB_GLUCOSE = "glucose"
        const val TAB_INSULIN = "insulin"
        const val TAB_ESTIMATE = "estimate"
        const val TAB_SETTINGS = "settings"
        private val TABS = listOf(TAB_GLUCOSE to "Glucose", TAB_INSULIN to "Insulin", TAB_ESTIMATE to "Estimate", TAB_SETTINGS to "Settings")
        private const val TICK_MS = 30_000L
        /** Spinner position of "Gluroo or Nightscout"; positions before it are Share regions in Share.REGIONS order. */
        private const val NIGHTSCOUT = 3
        private const val PICK_CLARITY = 7
        private const val DAY = 86_400_000L
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val pad = (16 * resources.displayMetrics.density).toInt()
        val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(pad, pad, pad, pad) }
        fun text(s: String, size: Float = 15f, bold: Boolean = false) = TextView(this).apply {
            text = s; textSize = size; if (bold) setTypeface(typeface, Typeface.BOLD); setPadding(0, pad / 2, 0, pad / 4)
        }
        column.addView(text("Settings", 24f, true))
        column.addView(text("A home-screen widget for glucose from Gluroo, any Nightscout site, or Dexcom Share: reading, trend, a 5- to 20-minute estimate and (from Nightscout sites) insulin on board. Read-only: it never changes anything at the source and never talks to the pump. It is a secondary display; rely on your CGM, app and pump alarms.", 13f))
        column.addView(text("Data source", 14f, true))
        val sources = listOf("Dexcom Share · United States", "Dexcom Share · outside the US", "Dexcom Share · Japan", "Gluroo or Nightscout (advanced)")
        val saved = Store.server(this)
        source = Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, sources)
            setSelection(if (Share.isShare(saved)) Share.REGIONS.indexOf(Share.region(saved!!)) else if (saved != null) NIGHTSCOUT else 0)
        }
        column.addView(source)
        sourceHelp = text("", 13f)
        column.addView(sourceHelp)
        urlLabel = text("Nightscout or Gluroo URL", 14f, true)
        column.addView(urlLabel)
        val savedHeader = Store.header(this)
        url = EditText(this).apply { setSingleLine(); setText(if (Share.isShare(saved)) savedHeader?.let { h -> try { Share.login(h).first } catch (e: Exception) { null } } ?: "" else saved ?: "") }
        column.addView(url)
        credentialLabel = text("Credential", 14f, true)
        column.addView(credentialLabel)
        kind = RadioGroup(this).apply {
            addView(RadioButton(this@MainActivity).apply { id = View.generateViewId(); text = "API secret (Gluroo, or a Nightscout site's API_SECRET)"; isChecked = true })
            addView(RadioButton(this@MainActivity).apply { id = View.generateViewId(); text = "API secret header (40 characters, already hashed)" })
            addView(RadioButton(this@MainActivity).apply { id = View.generateViewId(); text = "Read-only access token (Nightscout Admin Tools)" })
        }
        column.addView(kind)
        token = EditText(this).apply {
            hint = if (Store.header(this@MainActivity) != null) "Saved · leave blank to keep" else "Secret or token"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD; setSingleLine()
        }
        column.addView(token)
        source.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) { showSource() }
            override fun onNothingSelected(parent: AdapterView<*>?) { }
        }
        showSource()
        mmol = CheckBox(this).apply { text = "Show mmol/L"; isChecked = Store.mmol(this@MainActivity) }
        column.addView(mmol)
        column.addView(Button(this).apply { text = "Save and start"; setOnClickListener { saveAndStart() } })
        column.addView(Button(this).apply { text = "Stop"; setOnClickListener {
            Store.setEnabled(this@MainActivity, false); GlucoseService.stop(this@MainActivity); status.text = "Stopped. The widget keeps the last reading, marked STALE once old."
        } })
        status = text("", 14f)
        column.addView(status)
        column.addView(text("Estimate", 14f, true))
        column.addView(text("How far ahead the widget and notification look. Shorter estimates miss by less; 20 minutes gives more warning. Low and high notices are not affected.", 13f))
        val choices = Reading.ESTIMATE_CHOICES
        column.addView(Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, choices.map { "$it minutes ahead" })
            setSelection(maxOf(0, choices.indexOf(Store.estimateMinutes(this@MainActivity))))
            onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                    if (choices[position] == Store.estimateMinutes(this@MainActivity)) return
                    Store.saveEstimateMinutes(this@MainActivity, choices[position])
                    GlucoseWidget.updateAll(this@MainActivity, Store.loadSnapshot(this@MainActivity))
                }
                override fun onNothingSelected(parent: AdapterView<*>?) { }
            }
        })
        fitState = text("", 13f)
        column.addView(fitState)
        fitButton = Button(this).apply { setOnClickListener { confirmFit() } }
        column.addView(fitButton)
        unfitButton = Button(this).apply { text = "Stop using fitted estimate"; setOnClickListener { stopFitted() } }
        column.addView(unfitButton)
        autoRefit = CheckBox(this).apply {
            text = "Refit automatically (checks weekly; switches only to a fit that scores better)"; isChecked = Store.autoRefit(this@MainActivity)
            setOnCheckedChangeListener { _, on -> Store.saveAutoRefit(this@MainActivity, on) }
        }
        column.addView(autoRefit)
        column.addView(text("Dexcom Share keeps only 24 hours, so N8 saves readings on this phone as they arrive and can fit after about two weeks. To fit at once, import a Dexcom Clarity export (Clarity › Export, 30 or 90 days). Only times and glucose values are read; names and device details in the file are skipped.", 13f))
        importButton = Button(this).apply { text = "Import Dexcom Clarity export"; setOnClickListener { pickClarity() } }
        column.addView(importButton)
        pumpBox = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        pumpBox.addView(text("Pump data late notice", 14f, true))
        pumpBox.addView(text("A notification, not an alarm: says once when no new pump data has reached the site for a while, so insulin on board may be missing recent doses. The phone sees only the newest pump record on the site, which can run up to 30 minutes old when the basal rate is steady, so it waits 30 minutes longer than the time chosen. Held overnight (22:00-07:00) unless turned on below; still late at 07:00, it says so then. With the screen off it checks about every 30 minutes (one small request).", 13f))
        val pumpChoices = listOf(-1) + PumpAlert.CHOICES
        pumpBox.addView(Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item,
                pumpChoices.map { if (it < 0) "Off" else if (it % 60 == 0) "After ${it / 60} hours" else "After $it minutes" })
            setSelection(maxOf(0, pumpChoices.indexOf(Store.pumpAlertMinutes(this@MainActivity))))
            onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                    val c = this@MainActivity
                    if (pumpChoices[position] == Store.pumpAlertMinutes(c)) return
                    Store.savePumpAlertMinutes(c, pumpChoices[position])
                    PumpNotice.clear(c)
                    try { PumpCheckJob.schedule(c) } catch (e: Exception) { }
                }
                override fun onNothingSelected(parent: AdapterView<*>?) { }
            }
        })
        pumpBox.addView(CheckBox(this).apply {
            text = "Also overnight (22:00-07:00)"; isChecked = Store.pumpAlertAtNight(this@MainActivity)
            setOnCheckedChangeListener { _, on -> Store.savePumpAlertAtNight(this@MainActivity, on) }
        })
        column.addView(pumpBox)
        showSource()
        column.addView(text("Add the widget", 14f, true))
        column.addView(text("Long-press the home screen › Widgets › N8 Glucose. Or use the button below, if your launcher supports it. Resize it for more: small shows the reading, large adds a 3-hour graph. Tap a part of it to open that history here.", 13f))
        column.addView(Button(this).apply { text = "Add widget to home screen"; setOnClickListener { pinWidget() } })
        column.addView(Button(this).apply { text = "Widget appearance"; setOnClickListener { startActivity(Intent(this@MainActivity, WidgetSettingsActivity::class.java)) } })
        column.addView(text("Keep it running", 14f, true))
        column.addView(text("Some phones stop background apps. Set N8 Glucose's battery use to Unrestricted. It fetches glucose only while the screen is on (plus the pump data check, if on), so the cost is small.", 13f))
        column.addView(Button(this).apply { text = "Battery settings for N8 Glucose"; setOnClickListener {
            try { startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName"))) } catch (e: Exception) { }
        } })
        column.addView(Button(this).apply { text = "Forget connection"; setOnClickListener {
            GlucoseService.stop(this@MainActivity); Store.clear(this@MainActivity); LearnedEstimate.current = null; url.setText(""); token.setText("")
            GlucoseWidget.updateAll(this@MainActivity, Snapshot()); status.text = "Connection, fit and saved readings removed from this phone."; showFit()
        } })
        val scroll = ScrollView(this).apply { addView(column) }
        styleButtons(column)
        buildTabs(scroll)
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        showState()
    }

    private val screens = HashMap<String, Screen>()
    private val tabViews = HashMap<String, View>()
    private val tabButtons = HashMap<String, TextView>()
    private var tab = TAB_GLUCOSE
    private val ticker = android.os.Handler(android.os.Looper.getMainLooper())
    private val tick = object : Runnable { override fun run() { screens[tab]?.refresh(); ticker.postDelayed(this, TICK_MS) } }

    /** Glucose, Insulin, Estimate and Settings tabs along the bottom; Settings is the setup screen. */
    private fun buildTabs(settings: View) {
        window.statusBarColor = Palette.BG; window.navigationBarColor = Palette.BG
        val ui = Ui(this)
        screens[TAB_GLUCOSE] = GlucoseScreen(this, worker)
        screens[TAB_INSULIN] = InsulinScreen(this, worker)
        screens[TAB_ESTIMATE] = EstimateScreen(this, worker)
        val content = android.widget.FrameLayout(this)
        for ((key, _) in TABS) {
            val v = screens[key]?.view ?: settings
            tabViews[key] = v; v.visibility = View.GONE
            content.addView(v, android.widget.FrameLayout.LayoutParams(-1, -1))
        }
        val bar = ui.row().apply { setBackgroundColor(Palette.CARD); setPadding(ui.dp(6), ui.dp(4), ui.dp(6), ui.dp(4)) }
        for ((key, label) in TABS) {
            val b = ui.text(label, 13f, Palette.MUTED).apply {
                gravity = android.view.Gravity.CENTER; setPadding(0, ui.dp(10), 0, ui.dp(10))
                setOnClickListener { show(key) }
            }
            tabButtons[key] = b; bar.addView(ui.weighted(b))
        }
        val root = ui.column().apply {
            setBackgroundColor(Palette.BG); fitsSystemWindows = true
            addView(content, LinearLayout.LayoutParams(-1, 0, 1f)); addView(bar, LinearLayout.LayoutParams(-1, -2))
        }
        setContentView(root)
        show(startTab(intent))
    }

    /** Calm Night buttons on the Settings tab: rounded, sentence case; Save and start filled teal, Forget coral. */
    private fun styleButtons(v: View) {
        if (v is android.view.ViewGroup) { for (i in 0 until v.childCount) styleButtons(v.getChildAt(i)); return }
        if (v is Button && v !is android.widget.CompoundButton) Ui(this).styleButton(v, primary = v.text == "Save and start", danger = v.text == "Forget connection")
    }

    /** Not connected yet: Settings. Otherwise the tab the widget asked for, or Glucose. */
    private fun startTab(i: Intent?): String {
        if (Store.header(this) == null) return TAB_SETTINGS
        return i?.getStringExtra(EXTRA_TAB)?.takeIf { t -> TABS.any { it.first == t } } ?: TAB_GLUCOSE
    }

    private fun show(key: String) {
        tab = key
        for ((k, v) in tabViews) v.visibility = if (k == key) View.VISIBLE else View.GONE
        for ((k, b) in tabButtons) {
            b.setTextColor(if (k == key) Palette.TEAL else Palette.MUTED)
            b.typeface = if (k == key) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
        }
        screens[key]?.refresh()
        if (key == TAB_SETTINGS) showState()
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        intent?.getStringExtra(EXTRA_TAB)?.let { show(startTab(intent)) }
    }

    override fun onPause() { ticker.removeCallbacks(tick); super.onPause() }

    override fun onResume() { super.onResume(); showState(); screens[tab]?.refresh(); ticker.removeCallbacks(tick); ticker.postDelayed(tick, TICK_MS) }
    override fun onDestroy() { worker.shutdown(); super.onDestroy() }

    private fun showState() {
        if (!::status.isInitialized) return
        val s = Store.loadSnapshot(this)
        val r = s.reading
        status.text = when {
            Store.header(this) == null -> "Not connected yet."
            !Store.enabled(this) -> "Connected, but stopped."
            r == null -> s.status
            else -> "Running · last reading " + Format.value(r.mgdl, Store.mmol(this)) + " " + Format.age(System.currentTimeMillis() - r.time) + " · " + s.status
        }
        showFit()
    }

    private fun keptDays() = Store.history(this).days(System.currentTimeMillis() - ModelFitter.FIT_DAYS * DAY)

    private fun showFit() {
        val m = Store.fitted(this)
        val date = m?.fittedMillis()
        val kept = "%.1f".format(java.util.Locale.ROOT, keptDays())
        fitState.text = if (m == null)
            "Built-in damped trend. Fitting it to this person's own last ${ModelFitter.FIT_DAYS} days usually makes it closer; the fit is checked before it is used. Saved on this phone: $kept days."
        else "Fitted" + (if (date != null) " on " + java.text.DateFormat.getDateInstance().format(java.util.Date(date)) else "") +
            " to ${Math.round(m.days)} days: average miss ${"%.1f".format(java.util.Locale.ROOT, m.fittedMiss)} vs ${"%.1f".format(java.util.Locale.ROOT, m.dampedMiss)} mg/dL for the damped trend." +
            (if (date != null && System.currentTimeMillis() - date > 45 * DAY) (if (Store.autoRefit(this)) " Over 45 days old: newer fits have not scored better." else " Over 45 days old; refit it.") else "")
        fitButton.isEnabled = !fitting
        fitButton.text = if (fitting) "Fitting…" else if (m == null) "Fit estimate to my data" else "Refit estimate to my data"
        unfitButton.isEnabled = !fitting && m != null
        importButton.isEnabled = !fitting
    }

    private fun isShareSelected() = source.selectedItemPosition < NIGHTSCOUT

    /** Switches the fields between a Nightscout address and credential, and a Dexcom username and password; keeps what was typed for the other. */
    private fun showSource() {
        val share = isShareSelected()
        if (shownShare != null && shownShare != share) { val typed = url.text.toString(); url.setText(otherText); otherText = typed; token.setText("") }
        shownShare = share
        kind.visibility = if (share) View.GONE else View.VISIBLE
        if (::pumpBox.isInitialized) pumpBox.visibility = if (share) View.GONE else View.VISIBLE
        sourceHelp.text = if (share) "Reads straight from Dexcom Share (unofficial; Dexcom may change it). Use the login of the account that shares, not a follower's. Share must be on with at least one follower. Glucose only: no insulin on board. The estimate is fitted from readings saved on this phone (or an imported Clarity export)."
            else "Gluroo: Connections › DIY / Nightscout (Loop) gives the URL and API secret. Own Nightscout: your site address, plus a read-only access token (Admin Tools)."
        urlLabel.text = if (share) "Dexcom username, email or phone number" else "Nightscout or Gluroo URL"
        url.hint = if (share) "The account that shares" else "https://your-id.ns.gluroo.com or https://yoursite.example.com"
        url.inputType = if (share) InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_EMAIL_ADDRESS else InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
        credentialLabel.text = if (share) "Dexcom password" else "Credential"
        val savedMatches = Store.header(this)?.let { Share.isCredential(it) == share } == true
        token.hint = if (savedMatches) "Saved · leave blank to keep" else if (share) "Password" else "Secret or token"
    }

    private fun credentialFromForm(): String {
        val typed = token.text.toString()
        if (typed.isBlank()) return Store.header(this)?.takeIf { !Share.isCredential(it) } ?: throw IllegalArgumentException("Enter the API secret or access token.")
        return when (kind.indexOfChild(kind.findViewById(kind.checkedRadioButtonId))) {
            1 -> Gluroo.header(typed, true)
            2 -> Gluroo.accessToken(typed)
            else -> Gluroo.header(typed, false)
        }
    }

    private fun saveAndStart() {
        val server: String; val header: String
        if (isShareSelected()) {
            val user = url.text.toString().trim()
            try {
                server = Share.SOURCE_PREFIX + Share.REGIONS[source.selectedItemPosition]
                val stored = Store.header(this)
                val sameLogin = stored != null && Share.isCredential(stored) && Share.login(stored).first == user
                header = if (token.text.isEmpty()) {
                    if (!sameLogin || server != Store.server(this)) throw IllegalArgumentException("Enter the Dexcom password for this login.")
                    stored!!
                } else Share.credential(user, token.text.toString())
            } catch (e: IllegalArgumentException) { status.text = e.message; return }
            if (server != Store.server(this) || header != Store.header(this)) {
                AlertDialog.Builder(this).setTitle("Confirm Dexcom Share")
                    .setMessage("N8 will sign in to Dexcom Share as $user and read the newest glucose readings, about every 5 minutes while the screen is on. It never changes anything in the account.\n\nDexcom Share has no official interface for apps like this one; Dexcom may change or block it at any time. Keep the Dexcom app and its alerts as the alarm.")
                    .setPositiveButton("Continue") { _, _ -> check(server, header) }.setNegativeButton("Cancel", null).show()
            } else check(server, header)
            return
        }
        try {
            server = Gluroo.validateServer(url.text.toString())
            if (token.text.isBlank() && server != Store.server(this)) throw IllegalArgumentException("Enter the credential for this URL.")
            header = credentialFromForm()
        } catch (e: IllegalArgumentException) { status.text = e.message; return }
        if (!Gluroo.isGluroo(server) && server != Store.server(this)) {
            AlertDialog.Builder(this).setTitle("Confirm Nightscout site")
                .setMessage("N8 will send your credential to $server.\n\nOnly continue if this is your own Nightscout site.")
                .setPositiveButton("Continue") { _, _ -> check(server, header) }.setNegativeButton("Cancel", null).show()
        } else check(server, header)
    }

    private fun check(server: String, header: String) {
        val useMmol = mmol.isChecked
        val source = Gluroo.sourceName(server)
        status.text = "Checking with $source…"
        worker.execute {
            // One test read, so a wrong URL or credential shows up here rather than silently in the widget.
            var accountId: String? = null
            val result = try {
                if (Share.isShare(server)) {
                    val keep = if (server == Store.server(this) && header == Store.header(this)) Store.shareAccountId(this) else null
                    Share.Client(Share.region(server), header, keep).also { it.latest(System.currentTimeMillis()); accountId = it.accountId }
                } else Gluroo.entries(server, header, System.currentTimeMillis())
                null
            } catch (e: ShareException) {
                when {
                    e.locked -> "Dexcom has paused sign-ins for this account after too many attempts. Wait a while, then try again."
                    e.auth -> "Dexcom refused the sign-in. Check the username and password, the region, and that this is the account that shares (not a follower's)."
                    else -> "Dexcom Share answered with an error (${e.code ?: "HTTP " + e.status}). Try again later."
                }
            } catch (e: ApiException) {
                when (e.status) { 401, 403 -> "$source rejected the credential. Check it and its type."; 429 -> "$source's daily request limit is used up; try after 00:00 UTC."; else -> "$source answered HTTP ${e.status}. Check the URL." }
            } catch (e: Exception) { "Could not reach $source. Check the URL and the phone's connection." }
            runOnUiThread {
                if (result != null) { status.text = result; return@runOnUiThread }
                Store.saveConnection(this, server, header, useMmol)
                if (accountId != null) Store.saveShareAccountId(this, accountId)
                Store.setEnabled(this, true)
                token.setText(""); token.hint = "Saved · leave blank to keep"
                GlucoseService.start(this)
                status.text = "Connected. The widget and notification update every few minutes while the screen is on."
            }
        }
    }

    private fun confirmFit() {
        val server = Store.server(this); val header = Store.header(this)
        val nightscout = server != null && header != null && !Share.isShare(server)
        val kept = keptDays()
        if (!nightscout && kept < ModelFitter.MIN_DAYS) {
            fitState.text = "Fitting needs at least ${ModelFitter.MIN_DAYS} days of readings; this phone has " + "%.1f".format(java.util.Locale.ROOT, kept) +
                ". Dexcom Share keeps only 24 hours, so N8 saves readings as they arrive; or import a Dexcom Clarity export to fit now. The built-in damped trend stays in use."
            return
        }
        val from = if (nightscout) "N8 will download the last ${ModelFitter.FIT_DAYS} days of CGM readings from ${Gluroo.sourceName(server!!)} (one request, a few MB; use Wi-Fi if data is limited), add them to the readings saved on this phone, and fit"
            else "N8 will fit on the last ${ModelFitter.FIT_DAYS} days of readings saved on this phone"
        AlertDialog.Builder(this).setTitle("Fit estimate")
            .setMessage("$from the estimate on this phone (20 minutes, and 5/10/15 where a fit beats the built-in trend), and show how it scores on weeks it was not fitted on before you decide.\n\nNothing is uploaded. Only times and glucose values are kept, on this phone. Low and high notices are not affected.")
            .setPositiveButton("Continue") { _, _ -> fit(if (nightscout) server else null, if (nightscout) header else null) }.setNegativeButton("Cancel", null).show()
    }

    /** Fits on the readings kept on this phone; with a Nightscout or Gluroo site, its history is downloaded and merged first. */
    private fun fit(server: String?, header: String?) {
        fitting = true; showFit()
        val useMmol = Store.mmol(this)
        val current = Store.fitted(this)
        val history = Store.history(this)
        worker.execute {
            var model: FittedModel? = null
            val message = try {
                val now = System.currentTimeMillis()
                val since = now - ModelFitter.FIT_DAYS * DAY
                if (server != null && header != null) history.merge(Reading.parseAll(Gluroo.history(server, header, since, now), now), now)
                val result = ModelFitter.fit(history.since(since), now, current)
                if (result.usable) model = result.model
                ModelFitter.report(result, useMmol) + if (result.usable) "" else "\n\nThe shown estimate is unchanged."
            } catch (e: ApiException) {
                when (e.status) { 401, 403 -> "The site refused the history request (HTTP ${e.status}). Check the credential."; 429 -> "The site's daily request limit is used up. Try again after 00:00 UTC."; else -> "The site answered HTTP ${e.status}. Try again later." }
            } catch (e: OutOfMemoryError) { "Not enough memory on this phone to fit 30 days." }
            catch (e: Exception) { "Could not download or fit the history. Check the connection and try again later." }
            runOnUiThread {
                fitting = false; showFit()
                if (isFinishing) return@runOnUiThread
                val dialog = AlertDialog.Builder(this).setTitle("Fit estimate").setMessage(message)
                val ready = model
                if (ready != null) dialog.setPositiveButton("Use it") { _, _ ->
                    Store.saveFitted(this, ready); LearnedEstimate.current = ready; showFit()
                    fitState.text = fitState.text.toString() + " Shows from the next reading." +
                        if (Store.autoRefit(this)) " Checked again weekly." else " Refit every few weeks, or turn on automatic refit."
                }.setNegativeButton("Not now", null)
                else dialog.setPositiveButton("OK", null)
                dialog.show()
            }
        }
    }

    private fun pickClarity() {
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE); type = "*/*"
            putExtra(Intent.EXTRA_MIME_TYPES, arrayOf("text/csv", "text/comma-separated-values", "text/plain", "application/vnd.ms-excel", "application/octet-stream"))
        }
        try { startActivityForResult(intent, PICK_CLARITY) } catch (e: Exception) { fitState.text = "No file picker is available on this phone." }
    }

    @Deprecated("Activity result API needs AndroidX; this app has no dependencies.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != PICK_CLARITY || resultCode != RESULT_OK) return
        val uri = data?.data ?: return
        importClarity(uri)
    }

    /** Reads a Clarity export on the worker (times and glucose values only), lines it up with kept readings, saves it, then offers a fit. */
    private fun importClarity(uri: Uri) {
        fitting = true; showFit()
        fitState.text = "Reading the Clarity export…"
        val history = Store.history(this)
        worker.execute {
            var added = 0; var ready = false
            val message = try {
                val now = System.currentTimeMillis()
                val parsed = contentResolver.openInputStream(uri)?.use { stream ->
                    ClarityImport.parse(stream.bufferedReader(Charsets.UTF_8), java.time.ZoneId.systemDefault())
                } ?: throw IllegalArgumentException("The file could not be opened.")
                if (parsed.readings.isEmpty()) throw IllegalArgumentException("The export has no glucose readings.")
                val shift = ClarityImport.offsetHours(parsed.readings, history.since(0))
                val readings = if (shift == 0) parsed.readings else parsed.readings.map { Reading(it.mgdl, it.time + shift * 3_600_000L, null) }
                val recent = readings.count { it.time >= now - LocalHistory.KEEP_DAYS * DAY }
                added = history.merge(readings, now)
                val days = history.days(now - ModelFitter.FIT_DAYS * DAY)
                ready = days >= ModelFitter.MIN_DAYS
                "Read ${readings.size} readings" + (if (parsed.skipped > 0) " (${parsed.skipped} skipped: High, Low or unreadable)" else "") + "; " +
                    "$added new" + (if (recent < readings.size) ", ${readings.size - recent} older than ${LocalHistory.KEEP_DAYS} days left out" else "") + "." +
                    (if (shift != 0) " Times were shifted ${if (shift > 0) "+" else ""}$shift h to match readings already saved (the phone's time zone differs from the export's)." else "") +
                    "\n\nSaved on this phone for fitting: " + "%.1f".format(java.util.Locale.ROOT, days) + " of the last ${ModelFitter.FIT_DAYS} days." +
                    if (ready) " Fit the estimate now?" else " Fitting needs ${ModelFitter.MIN_DAYS.toInt()} days; export a longer period from Clarity."
            } catch (e: IllegalArgumentException) { e.message ?: "This file could not be read." }
            catch (e: OutOfMemoryError) { "Not enough memory on this phone to read this file." }
            catch (e: Exception) { "This file could not be read." }
            runOnUiThread {
                fitting = false; showFit()
                if (isFinishing) return@runOnUiThread
                val dialog = AlertDialog.Builder(this).setTitle("Import Dexcom Clarity export").setMessage(message)
                if (ready) dialog.setPositiveButton("Fit now") { _, _ ->
                    // Nightscout sources ask first (the fit also downloads); otherwise only saved readings are used, so fit straight away.
                    val server = Store.server(this)
                    if (server != null && Store.header(this) != null && !Share.isShare(server)) confirmFit() else fit(null, null)
                }.setNegativeButton("Later", null)
                else dialog.setPositiveButton("OK", null)
                dialog.show()
            }
        }
    }

    private fun stopFitted() {
        AlertDialog.Builder(this).setTitle("Stop using fitted estimate")
            .setMessage("Go back to the built-in damped-trend estimate? The saved fit is deleted; you can fit again at any time.")
            .setPositiveButton("Stop using it") { _, _ -> Store.saveFitted(this, null); LearnedEstimate.current = null; showFit() }
            .setNegativeButton("Cancel", null).show()
    }

    private fun pinWidget() {
        val manager = getSystemService(AppWidgetManager::class.java)
        if (manager.isRequestPinAppWidgetSupported) manager.requestPinAppWidget(ComponentName(this, GlucoseWidget::class.java), null, null)
        else status.text = "This launcher can't add widgets from an app; use long-press on the home screen."
    }
}
