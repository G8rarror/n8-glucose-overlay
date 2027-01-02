package com.n8.glucose

import android.content.Context
import android.content.SharedPreferences
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** What the widget and notification show; saved so they can be redrawn after the app process restarts. */
class Snapshot(
    val reading: Reading? = null,
    val iob: Double? = null,
    val iobTime: Long = 0,
    val status: String = "Open N8 Glucose to connect",
    val error: Boolean = false,
) {
    companion object {
        const val IOB_SHOW_MS = 25 * 60_000L
        const val STALE_MS = 10 * 60_000L
    }
    fun iobShowable(now: Long) = iob != null && now - iobTime <= IOB_SHOW_MS

    fun toJson(): String = JSONObject().apply {
        reading?.let { r ->
            put("mgdl", r.mgdl); put("time", r.time); put("direction", r.direction ?: "")
            r.delta?.let { put("delta", it) }; r.forecast?.let { put("forecast", it) }
            r.forecastLow?.let { put("lo", it) }; r.forecastHigh?.let { put("hi", it) }
            put("noisy", r.noisy); put("quality", r.quality.kind.code); put("qualitySize", r.quality.size); put("lowNow", r.lowNow); r.lowInMinutes?.let { put("lowIn", it) }; r.highInMinutes?.let { put("highIn", it) }
            fun arr(a: Array<Double?>?) = a?.let { JSONArray().apply { it.forEach { x -> put(x ?: JSONObject.NULL) } } }
            arr(r.ahead)?.let { put("ahead", it) }; arr(r.aheadLow)?.let { put("aheadLo", it) }; arr(r.aheadHigh)?.let { put("aheadHi", it) }
        }
        iob?.let { put("iob", it) }; put("iobTime", iobTime); put("status", status); put("error", error)
    }.toString()

    fun with(reading: Reading? = this.reading, iob: Double? = this.iob, iobTime: Long = this.iobTime, status: String = this.status, error: Boolean = this.error) =
        Snapshot(reading, iob, iobTime, status, error)
}

/** Widget appearance. text: 0 small, 1 medium, 2 large. opacity: background, percent. */
class WidgetLook(val opacity: Int = DEFAULT_OPACITY, val text: Int = 1, val iob: Boolean = true, val change: Boolean = true, val estimate: Boolean = true, val graph: Boolean = true) {
    companion object { const val DEFAULT_OPACITY = 92 }
    val scale: Float get() = when (text) { 0 -> 0.88f; 2 -> 1.15f; else -> 1f }
    fun with(opacity: Int = this.opacity, text: Int = this.text, iob: Boolean = this.iob, change: Boolean = this.change, estimate: Boolean = this.estimate, graph: Boolean = this.graph) =
        WidgetLook(opacity, text, iob, change, estimate, graph)
}

object Store {
    private const val KEY_ALIAS = "n8-gluroo-header"
    fun prefs(c: Context): SharedPreferences = c.getSharedPreferences("n8", Context.MODE_PRIVATE)

    fun server(c: Context): String? = prefs(c).getString("server", null)
    fun mmol(c: Context) = prefs(c).getBoolean("mmol", false)
    fun enabled(c: Context) = prefs(c).getBoolean("enabled", false)
    fun setEnabled(c: Context, on: Boolean) = prefs(c).edit().putBoolean("enabled", on).apply()

    fun header(c: Context): String? = try { prefs(c).getString("header", null)?.let { decrypt(it) } } catch (e: Exception) { null }

    fun saveConnection(c: Context, server: String, header: String, mmol: Boolean) {
        // A different source or login may be a different Dexcom account: look its ID up again.
        val keepId = server == server(c) && header == header(c)
        prefs(c).edit().putString("server", server).putString("header", encrypt(header)).putBoolean("mmol", mmol)
            .putBoolean("unauthorized", false).putInt("authFailures", 0).putLong("next", 0).apply { if (!keepId) remove("shareAccountId") }.apply()
    }
    /** Dexcom Share account ID saved after the first sign-in, so later sign-ins go by ID. */
    fun shareAccountId(c: Context): String? = prefs(c).getString("shareAccountId", null)
    fun saveShareAccountId(c: Context, id: String?) = prefs(c).edit().putString("shareAccountId", id).apply()
    fun saveUnits(c: Context, mmol: Boolean) = prefs(c).edit().putBoolean("mmol", mmol).apply()

    /** Which estimate the widget and notification show: 5, 10, 15 or 20 minutes ahead; anything else (or unset) is 20. */
    fun estimateMinutes(c: Context) = validMinutes(prefs(c).getInt("estimateMinutes", Reading.FORECAST_MINUTES))
    fun saveEstimateMinutes(c: Context, minutes: Int) = prefs(c).edit().putInt("estimateMinutes", validMinutes(minutes)).apply()
    fun validMinutes(minutes: Int) = if (minutes in Reading.ESTIMATE_CHOICES) minutes else Reading.FORECAST_MINUTES

    /** The saved fit (numbers only, no readings), or null to show the damped trend. */
    fun fitted(c: Context): FittedModel? = FittedModel.fromJson(prefs(c).getString("fitted", null))
    fun saveFitted(c: Context, m: FittedModel?) = prefs(c).edit().apply { if (m == null) remove("fitted") else putString("fitted", m.toJson()) }.apply()

    /** Refit automatically (ModelFitter.refitDue); on unless turned off. */
    fun autoRefit(c: Context) = prefs(c).getBoolean("autoRefit", true)
    fun saveAutoRefit(c: Context, on: Boolean) = prefs(c).edit().putBoolean("autoRefit", on).apply()
    fun lastRefitCheck(c: Context): Long? = prefs(c).getLong("lastRefitCheck", 0).takeIf { it > 0 }
    fun saveLastRefitCheck(c: Context, t: Long) = prefs(c).edit().putLong("lastRefitCheck", t).apply()

    /** "Pump data late" notice (PumpAlert): minutes, or -1 for off; unset or unexpected is the default. */
    fun pumpAlertMinutes(c: Context) = prefs(c).getInt("pumpAlertMinutes", PumpAlert.DEFAULT_MINUTES).let { if (it == -1 || it in PumpAlert.CHOICES) it else PumpAlert.DEFAULT_MINUTES }
    fun savePumpAlertMinutes(c: Context, minutes: Int) = prefs(c).edit().putInt("pumpAlertMinutes", minutes).apply()
    fun pumpAlertAtNight(c: Context) = prefs(c).getBoolean("pumpAlertAtNight", false)
    fun savePumpAlertAtNight(c: Context, on: Boolean) = prefs(c).edit().putBoolean("pumpAlertAtNight", on).apply()
    /** Newest pump treatment time seen on the site, when it was last read successfully, and whether this late spell was already told. */
    fun pumpTime(c: Context): Long? = prefs(c).getLong("pumpTime", 0).takeIf { it > 0 }
    fun pumpChecked(c: Context): Long? = prefs(c).getLong("pumpChecked", 0).takeIf { it > 0 }
    fun savePumpCheck(c: Context, pumpTime: Long?, checked: Long) = prefs(c).edit().putLong("pumpTime", pumpTime ?: 0).putLong("pumpChecked", checked).apply()
    fun pumpTold(c: Context) = prefs(c).getBoolean("pumpTold", false)
    fun savePumpTold(c: Context, told: Boolean) = prefs(c).edit().putBoolean("pumpTold", told).apply()

    private var history: LocalHistory? = null
    /** The one LocalHistory for this process, shared by the service and the screen. */
    @Synchronized fun history(c: Context): LocalHistory =
        history ?: LocalHistory(java.io.File(c.applicationContext.filesDir, LocalHistory.FILE_NAME)).also { history = it }

    private var iobLog: IobLog? = null
    @Synchronized fun iobLog(c: Context): IobLog =
        iobLog ?: IobLog(java.io.File(c.applicationContext.filesDir, IobLog.FILE_NAME)).also { iobLog = it }

    /** Widget appearance; applies to every N8 widget. */
    fun widgetLook(c: Context) = prefs(c).let {
        WidgetLook(it.getInt("wOpacity", WidgetLook.DEFAULT_OPACITY).coerceIn(0, 100), it.getInt("wText", 1).coerceIn(0, 2),
            it.getBoolean("wIob", true), it.getBoolean("wChange", true), it.getBoolean("wEstimate", true), it.getBoolean("wGraph", true))
    }
    fun saveWidgetLook(c: Context, w: WidgetLook) = prefs(c).edit().putInt("wOpacity", w.opacity).putInt("wText", w.text)
        .putBoolean("wIob", w.iob).putBoolean("wChange", w.change).putBoolean("wEstimate", w.estimate).putBoolean("wGraph", w.graph).apply()

    fun loadPolicy(c: Context) = prefs(c).let { PollPolicy(it.getLong("next", 0), it.getLong("lastAttempt", 0), it.getInt("failures", 0), it.getBoolean("unauthorized", false), it.getInt("authFailures", 0).coerceIn(0, PollPolicy.MAX_AUTH_FAILURES)) }
    fun savePolicy(c: Context, p: PollPolicy) = prefs(c).edit().putLong("next", p.next).putLong("lastAttempt", p.lastAttempt)
        .putInt("failures", p.failures).putBoolean("unauthorized", p.unauthorized).putInt("authFailures", p.authFailures).apply()

    fun saveSnapshot(c: Context, s: Snapshot) = prefs(c).edit().putString("snapshot", s.toJson()).apply()
    fun loadSnapshot(c: Context): Snapshot {
        val text = prefs(c).getString("snapshot", null) ?: return Snapshot()
        return try {
            val o = JSONObject(text)
            val reading = if (o.has("mgdl")) Reading(o.getInt("mgdl"), o.getLong("time"), o.optString("direction").ifEmpty { null }).apply {
                if (o.has("delta")) delta = o.getDouble("delta"); if (o.has("forecast")) forecast = o.getDouble("forecast")
                if (o.has("lo")) forecastLow = o.getDouble("lo"); if (o.has("hi")) forecastHigh = o.getDouble("hi")
                noisy = o.optBoolean("noisy"); quality = SensorQuality.Result.fromCode(o.optString("quality", "ok"), o.optInt("qualitySize")); lowNow = o.optBoolean("lowNow"); if (o.has("lowIn")) lowInMinutes = o.getInt("lowIn"); if (o.has("highIn")) highInMinutes = o.getInt("highIn")
                fun arr(k: String) = o.optJSONArray(k)?.let { a -> Array(a.length()) { i -> if (a.isNull(i)) null else a.getDouble(i) } }
                ahead = arr("ahead"); aheadLow = arr("aheadLo"); aheadHigh = arr("aheadHi")
            } else null
            Snapshot(reading, if (o.has("iob")) o.getDouble("iob") else null, o.optLong("iobTime"), o.optString("status"), o.optBoolean("error"))
        } catch (e: Exception) { Snapshot() }
    }

    fun clear(c: Context) {
        prefs(c).edit().clear().apply()
        try { KeyStore.getInstance("AndroidKeyStore").apply { load(null) }.deleteEntry(KEY_ALIAS) } catch (e: Exception) { }
        // Saved readings go with the connection.
        synchronized(this) {
            history = null; java.io.File(c.applicationContext.filesDir, LocalHistory.FILE_NAME).delete()
            iobLog = null; java.io.File(c.applicationContext.filesDir, IobLog.FILE_NAME).delete()
        }
    }

    // The api-secret header is stored encrypted with a key kept in the Android Keystore; it never leaves this phone.
    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as SecretKey?)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        generator.init(KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
        return generator.generateKey()
    }
    private fun encrypt(text: String): String {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key()) }
        return Base64.encodeToString(cipher.iv + cipher.doFinal(text.toByteArray(Charsets.UTF_8)), Base64.NO_WRAP)
    }
    private fun decrypt(stored: String): String {
        val bytes = Base64.decode(stored, Base64.NO_WRAP)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes, 0, 12)) }
        return String(cipher.doFinal(bytes, 12, bytes.size - 12), Charsets.UTF_8)
    }
}
