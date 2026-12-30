package com.n8.glucose

import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.ByteArrayOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.util.Base64

/** A Dexcom Share error. auth: the sign-in was refused. locked: Dexcom paused sign-ins (too many attempts). session: sign in again. */
class ShareException(val code: String?, val status: Int) : Exception("Dexcom Share: " + (code ?: "HTTP $status")) {
    val locked get() = code?.contains("MaxAttempts", ignoreCase = true) == true
    val auth get() = locked || code == "AccountPasswordInvalid" || code == "AccountNotFound" || code == "InvalidPassword" || code?.startsWith("SSO_Authenticate") == true
    val session get() = code == "SessionNotValid" || code == "SessionIdNotFound"
}

/**
 * Reads the newest readings straight from Dexcom Share, for families without Nightscout. Mirrors src/DexcomShare.cs; keep in step.
 * Unofficial, undocumented interface (the one Nightscout's bridge, pydexcom and Home Assistant use); Dexcom may change it.
 * Needs the login of the account that shares, not a follower's. Signs in by stored account ID (the first time, looks the
 * ID up by username), reuses the session, signs in again once when it expires. Never writes anything to Dexcom.
 */
object Share {
    const val SOURCE_PREFIX = "dexcom-share:"
    const val CREDENTIAL_PREFIX = "share:"
    val REGIONS = listOf("us", "ous", "jp")
    private const val NULL_ID = "00000000-0000-0000-0000-000000000000"
    private val ID = Regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
    private val WT = Regex("Date\\((\\d{1,15})(?:[+-]\\d{4})?\\)")
    private val TREND_NAMES = arrayOf("None", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown", "NotComputable", "RateOutOfRange")
    private const val MAX_BYTES = 65536
    private const val USER_AGENT = "N8GlucoseAndroid/1.5.0"

    /** POST url with a JSON body; returns HTTP status and body. Replaced in unit tests. */
    var transport: (url: String, body: String) -> Pair<Int, String> = ::post

    fun isShare(server: String?) = server != null && server.startsWith(SOURCE_PREFIX) && server.removePrefix(SOURCE_PREFIX) in REGIONS
    fun region(server: String) = server.removePrefix(SOURCE_PREFIX)
    fun isCredential(stored: String?) = stored != null && stored.startsWith(CREDENTIAL_PREFIX)
    fun isId(text: String?) = text != null && ID.matches(text) && text != NULL_ID

    fun baseUrl(region: String) = when (region) {
        "jp" -> "https://share.dexcom.jp/ShareWebServices/Services/"
        "ous" -> "https://shareous1.dexcom.com/ShareWebServices/Services/"
        else -> "https://share2.dexcom.com/ShareWebServices/Services/"
    }
    /** The application IDs Dexcom's own apps send, as used by pydexcom and the Nightscout bridge. */
    fun applicationId(region: String) = if (region == "jp") "d8665ade-9673-4e27-9ff6-92db4ce13d13" else "d89443d2-327c-4a6f-89e5-496bbb0317db"

    /** The stored login: "share:" + base64(username) + ":" + base64(password). Kept only Keystore-encrypted. */
    fun credential(username: String, password: String): String {
        val user = username.trim()
        require(user.isNotEmpty() && user.length <= 254 && user.none { it.isISOControl() }) { "Enter the Dexcom username, email or phone number of the account that shares (not a follower's)." }
        require(password.isNotEmpty() && password.length <= 256 && password.none { it.isISOControl() }) { "Enter the Dexcom password." }
        val b = Base64.getEncoder()
        return CREDENTIAL_PREFIX + b.encodeToString(user.toByteArray(Charsets.UTF_8)) + ":" + b.encodeToString(password.toByteArray(Charsets.UTF_8))
    }
    /** Username and password from a stored login; IllegalArgumentException when malformed. */
    fun login(stored: String): Pair<String, String> {
        val parts = if (isCredential(stored)) stored.removePrefix(CREDENTIAL_PREFIX).split(':') else emptyList()
        require(parts.size == 2) { "The saved Dexcom login is unreadable. Enter it again." }
        val d = Base64.getDecoder()
        val pair = String(d.decode(parts[0]), Charsets.UTF_8) to String(d.decode(parts[1]), Charsets.UTF_8)
        credential(pair.first, pair.second)
        return pair
    }

    /** One signed-in session for one login. Lives as long as the app process; the account ID is saved by the caller. */
    class Client(private val region: String, stored: String, accountId: String?) {
        private val username: String
        private val password: String
        private var session: String? = null
        var accountId: String? = if (isId(accountId)) accountId!!.lowercase() else null
            private set
        init {
            require(region in REGIONS) { "Unknown Dexcom Share region." }
            val (u, p) = login(stored); username = u; password = p
        }
        fun matches(region: String, stored: String) = region == this.region && login(stored) == username to password

        /** Newest reading, analysed like Nightscout readings; null when Share has none. count: readings to ask for, up to 288 (24 hours) to fill a gap in LocalHistory. */
        fun latest(now: Long, count: Int = SensorQuality.READINGS_NEEDED): Reading? {
            val n = count.coerceIn(SensorQuality.READINGS_NEEDED, 288)
            if (session == null) signIn()
            val json = try { read(n) } catch (e: ShareException) {
                if (!e.session) throw e
                session = null; signIn(); read(n)
            }
            return parse(json, now)
        }
        private fun read(count: Int) = call("Publisher/ReadPublisherLatestGlucoseValues?sessionId=" + URLEncoder.encode(session, "UTF-8") + "&minutes=1440&maxCount=$count", "")
        private fun signIn() {
            val app = applicationId(region)
            if (accountId == null) {
                accountId = id(call("General/AuthenticatePublisherAccount", JSONObject().put("accountName", username).put("password", password).put("applicationId", app).toString()))
                    ?: throw ShareException("AccountPasswordInvalid", 500)
            }
            session = id(call("General/LoginPublisherAccountById", JSONObject().put("accountId", accountId).put("password", password).put("applicationId", app).toString()))
                ?: throw ShareException("AccountPasswordInvalid", 500)
        }
        private fun call(path: String, body: String): String {
            val (status, text) = transport(baseUrl(region) + path, body)
            if (status != 200) throw ShareException(errorCode(text), status)
            return text
        }
    }

    /** Share answers IDs as a JSON string; the all-zero ID means refused. */
    fun id(json: String): String? {
        val value = try { JSONTokener(json.trim()).nextValue() } catch (e: Exception) { null }
        return if (value is String && isId(value)) value.lowercase() else null
    }
    /** Share errors come back as HTTP 500 with {"Code":"SessionIdNotFound",...}. */
    fun errorCode(body: String): String? = try { JSONObject(body).optString("Code", "").takeIf { Regex("^[A-Za-z_]{1,80}$").matches(it) } } catch (e: Exception) { null }

    /** [{"WT":"Date(ms)","Value":120,"Trend":"Flat"},...] to the newest analysed reading. Trend may be a name or (older servers) a number. */
    fun parse(json: String, now: Long): Reading? {
        val array = try { JSONArray(json) } catch (e: Exception) { throw IllegalArgumentException("Expected a JSON array.") }
        val readings = ArrayList<Reading>()
        for (i in 0 until array.length()) {
            val o = array.optJSONObject(i) ?: continue
            val value = o.opt("Value")?.toString()?.toIntOrNull() ?: continue
            if (value < 1 || value > 1000) continue
            val m = WT.find(o.optString("WT", "")) ?: continue
            val time = m.groupValues[1].toLong()
            if (time > now + 120_000) continue
            val t = o.opt("Trend")?.toString()
            val direction = t?.toIntOrNull()?.let { n -> TREND_NAMES.getOrNull(n) } ?: t?.takeIf { it in TREND_NAMES }
            readings.add(Reading(value, time, direction))
        }
        if (array.length() > 0 && readings.isEmpty()) throw IllegalArgumentException("No valid CGM entry or timestamp.")
        return Reading.newestOf(readings)
    }

    private fun post(url: String, body: String): Pair<Int, String> {
        val connection = URL(url).openConnection() as HttpURLConnection
        try {
            connection.requestMethod = "POST"
            connection.instanceFollowRedirects = false
            connection.useCaches = false
            connection.connectTimeout = 15_000
            connection.readTimeout = 15_000
            connection.doOutput = true
            connection.setRequestProperty("Content-Type", "application/json")
            connection.setRequestProperty("Accept", "application/json")
            connection.setRequestProperty("User-Agent", USER_AGENT)
            connection.outputStream.use { it.write(body.toByteArray(Charsets.UTF_8)) }
            val status = connection.responseCode
            val stream = (if (status in 200..299) connection.inputStream else connection.errorStream) ?: return status to ""
            stream.use { input ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(8192)
                while (true) {
                    val n = input.read(buffer)
                    if (n < 0) break
                    out.write(buffer, 0, n)
                    if (out.size() > MAX_BYTES) throw IllegalArgumentException("Response too large")
                }
                return status to out.toString("UTF-8")
            }
        } finally {
            connection.disconnect()
        }
    }
}
