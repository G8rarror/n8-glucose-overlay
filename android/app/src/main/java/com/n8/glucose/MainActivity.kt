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

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val pad = (16 * resources.displayMetrics.density).toInt()
        val column = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(pad, pad, pad, pad) }
        fun text(s: String, size: Float = 15f, bold: Boolean = false) = TextView(this).apply {
            text = s; textSize = size; if (bold) setTypeface(typeface, Typeface.BOLD); setPadding(0, pad / 2, 0, pad / 4)
        }
        column.addView(text("N8 Glucose", 24f, true))
        column.addView(text("A home-screen widget for glucose from Gluroo, any Nightscout site, or Dexcom Share: reading, trend, a 5- to 20-minute estimate and (from Nightscout sites) insulin on board. Read-only: it never changes anything at the source and never talks to the pump. It is a secondary display; rely on your CGM, app and pump alarms.", 13f))
        column.addView(text("Data source", 14f, true))
        val sources = listOf("Gluroo or Nightscout", "Dexcom Share · United States", "Dexcom Share · outside the US", "Dexcom Share · Japan")
        val saved = Store.server(this)
        source = Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, sources)
            setSelection(if (Share.isShare(saved)) Share.REGIONS.indexOf(Share.region(saved!!)) + 1 else 0)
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
        column.addView(text("Add the widget", 14f, true))
        column.addView(text("Long-press the home screen › Widgets › N8 Glucose. Or use the button below, if your launcher supports it.", 13f))
        column.addView(Button(this).apply { text = "Add widget to home screen"; setOnClickListener { pinWidget() } })
        column.addView(text("Keep it running", 14f, true))
        column.addView(text("Some phones stop background apps. Set N8 Glucose's battery use to Unrestricted. It only fetches while the screen is on, so the cost is small.", 13f))
        column.addView(Button(this).apply { text = "Battery settings for N8 Glucose"; setOnClickListener {
            try { startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName"))) } catch (e: Exception) { }
        } })
        column.addView(Button(this).apply { text = "Forget connection"; setOnClickListener {
            GlucoseService.stop(this@MainActivity); Store.clear(this@MainActivity); LearnedEstimate.current = null; url.setText(""); token.setText("")
            GlucoseWidget.updateAll(this@MainActivity, Snapshot()); status.text = "Connection and fit removed from this phone."; showFit()
        } })
        val scroll = ScrollView(this).apply { addView(column); fitsSystemWindows = true }
        setContentView(scroll)
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        showState()
    }

    override fun onResume() { super.onResume(); showState() }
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

    private fun showFit() {
        val m = Store.fitted(this)
        val date = m?.fittedMillis()
        fitState.text = if (m == null)
            "Built-in damped trend. Fitting it to this person's own last ${ModelFitter.FIT_DAYS} days usually makes it closer; the fit is checked before you decide."
        else "Fitted" + (if (date != null) " on " + java.text.DateFormat.getDateInstance().format(java.util.Date(date)) else "") +
            " to ${Math.round(m.days)} days: average miss ${"%.1f".format(java.util.Locale.ROOT, m.fittedMiss)} vs ${"%.1f".format(java.util.Locale.ROOT, m.dampedMiss)} mg/dL for the damped trend." +
            (if (date != null && System.currentTimeMillis() - date > 45 * 86_400_000L) " Over 45 days old; refit it." else "")
        fitButton.isEnabled = !fitting
        fitButton.text = if (fitting) "Fitting…" else if (m == null) "Fit estimate to my data" else "Refit estimate to my data"
        unfitButton.isEnabled = !fitting && m != null
    }

    private fun isShareSelected() = source.selectedItemPosition > 0

    /** Switches the fields between a Nightscout address and credential, and a Dexcom username and password; keeps what was typed for the other. */
    private fun showSource() {
        val share = isShareSelected()
        if (shownShare != null && shownShare != share) { val typed = url.text.toString(); url.setText(otherText); otherText = typed; token.setText("") }
        shownShare = share
        kind.visibility = if (share) View.GONE else View.VISIBLE
        sourceHelp.text = if (share) "Reads straight from Dexcom Share (unofficial; Dexcom may change it). Use the login of the account that shares, not a follower's. Share must be on with at least one follower. Glucose only: no insulin on board, and no fitting (Share keeps 24 hours)."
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
                server = Share.SOURCE_PREFIX + Share.REGIONS[source.selectedItemPosition - 1]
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
        if (server == null || header == null) { fitState.text = "Connect first, then fit."; return }
        if (Share.isShare(server)) { fitState.text = "Fitting needs weeks of readings, and Dexcom Share keeps only 24 hours. The built-in damped trend stays in use; connect a Nightscout or Gluroo site with this person's history to fit."; return }
        AlertDialog.Builder(this).setTitle("Fit estimate")
            .setMessage("N8 will download the last ${ModelFitter.FIT_DAYS} days of CGM readings from ${Gluroo.sourceName(server)} (one request, a few MB; use Wi-Fi if data is limited), fit the estimate on this phone (20 minutes, and 5/10/15 where a fit beats the built-in trend), and show how it scores on weeks it was not fitted on before you decide.\n\nNothing is uploaded and the readings are not kept. Low and high notices are not affected.")
            .setPositiveButton("Continue") { _, _ -> fit(server, header) }.setNegativeButton("Cancel", null).show()
    }

    private fun fit(server: String, header: String) {
        fitting = true; showFit()
        val useMmol = Store.mmol(this)
        worker.execute {
            var model: FittedModel? = null
            val message = try {
                val now = System.currentTimeMillis()
                val json = Gluroo.history(server, header, now - ModelFitter.FIT_DAYS * 86_400_000L, now)
                val result = ModelFitter.fit(Reading.parseAll(json, now))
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
                    fitState.text = fitState.text.toString() + " Shows from the next reading. Refit about once a month."
                }.setNegativeButton("Not now", null)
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
