package com.n8.glucose

import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.security.MessageDigest

class ApiException(val status: Int) : Exception("HTTP $status")

/**
 * Read-only Nightscout client for Gluroo or any Nightscout site. Only GET requests, only the documented endpoints the
 * PC overlay uses (src/GlurooClient.cs; keep in step).
 */
object Gluroo {
    private val GLUROO_HOST = Regex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.ns\\.gluroo\\.com$", RegexOption.IGNORE_CASE)
    private val HEX40 = Regex("^[0-9a-fA-F]{40}$")
    private val PATH = Regex("^(/[A-Za-z0-9._~-]+)*/?$")
    private val API_SEGMENT = Regex("(^|/)api(/|$)", RegexOption.IGNORE_CASE)
    private val TOKEN = Regex("^[A-Za-z0-9._~-]{4,256}$")
    const val HISTORY_COUNT = 6
    /** Marks a stored Nightscout access token (sent as a bearer token) rather than an api-secret header. */
    const val TOKEN_PREFIX = "token:"
    private const val USER_AGENT = "N8GlucoseAndroid/1.7.0"

    /**
     * Any HTTPS Nightscout site, optionally on another port or under a path. Never plain HTTP, user info, a query,
     * a fragment or an API path. Returns https://host[:port][/path] without a trailing slash.
     */
    fun validateServer(text: String): String {
        val trimmed = text.trim()
        val uri = try { URI(trimmed) } catch (e: Exception) { null }
        val host = uri?.host
        val path = uri?.rawPath ?: ""
        if (uri == null || trimmed.contains('%') || uri.scheme != "https" || uri.rawUserInfo != null || uri.rawQuery != null || uri.rawFragment != null ||
            host == null || !PATH.matches(path) || API_SEGMENT.containsMatchIn(path))
            throw IllegalArgumentException("Enter the HTTPS address of your Nightscout site, such as https://your-id.ns.gluroo.com or https://yoursite.example.com, with no token or API path.")
        return "https://" + host.lowercase() + (if (uri.port != -1 && uri.port != 443) ":${uri.port}" else "") + path.trimEnd('/')
    }

    fun isGluroo(server: String?): Boolean {
        val uri = try { URI(server ?: return false) } catch (e: Exception) { return false }
        return uri.scheme == "https" && (uri.port == -1 || uri.port == 443) && (uri.rawPath.isNullOrEmpty() || uri.rawPath == "/") && uri.host != null && GLUROO_HOST.matches(uri.host)
    }

    fun sourceName(server: String?) = if (Share.isShare(server)) "Dexcom Share" else if (isGluroo(server)) "Gluroo" else "Nightscout"

    /** The api-secret header: SHA-1 of the plain API secret, or the 40-character header itself. */
    fun header(input: String, alreadyHashed: Boolean): String {
        val text = input.trim()
        if (alreadyHashed) {
            require(HEX40.matches(text)) { "The API secret header must be exactly 40 hexadecimal characters." }
            return text.lowercase()
        }
        require(text.isNotEmpty() && text.length <= 512 && text.none { it.isISOControl() }) { "Enter the API secret." }
        return MessageDigest.getInstance("SHA-1").digest(text.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
    }

    /** A Nightscout access token from Admin Tools, such as readable-0123456789abcdef. */
    fun accessToken(input: String): String {
        val text = input.trim().removePrefix(TOKEN_PREFIX)
        require(TOKEN.matches(text)) { "Enter the access token exactly as Nightscout's Admin Tools shows it, such as readable-0123456789abcdef." }
        return TOKEN_PREFIX + text
    }

    fun isToken(credential: String) = credential.startsWith(TOKEN_PREFIX)

    /** Checks a stored credential: a 40-character api-secret header, or a prefixed access token. */
    fun credential(stored: String) = if (isToken(stored)) accessToken(stored) else header(stored, true)

    /**
     * One request per poll: the trend uses the newest 30 minutes; the sensor-quality check looks back over more readings. After the
     * screen was off, `count` asks for enough to fill the saved readings' gap (LocalHistory.gapCount, at most 24 hours), in the same request.
     */
    fun entries(server: String, header: String, now: Long, count: Int = SensorQuality.READINGS_NEEDED): Reading? =
        Reading.parse(get(server, header, "/api/v1/entries.json?count=$count", if (count > SensorQuality.READINGS_NEEDED) 2 * 1024 * 1024 else 65536), now)

    /** CGM entries since a time, for fitting the estimate. One GET, only when someone asks for a fit. */
    fun history(server: String, header: String, sinceMillis: Long, now: Long): String {
        val count = Math.ceil((now - sinceMillis) / 86_400_000.0 * 300).toInt() + 50
        return get(server, header, "/api/v1/entries.json?count=$count&find%5Bdate%5D%5B%24gte%5D=$sinceMillis", 16 * 1024 * 1024, 120_000)
    }

    /** Insulin on board as the site reports it, or null if it reports none. */
    fun iob(server: String, header: String): Double? = parseIob(get(server, header, "/api/v1/devicestatus.json?count=1"))

    /** Newest pump basal/bolus time on the site, for the "Pump data late" notice. One small GET (5 records). */
    fun pumpTime(server: String, header: String, now: Long): Long? =
        PumpAlert.newestPumpTreatment(get(server, header, "/api/v1/treatments.json?count=5"), now)

    /** Gluroo: glurooIob. Loop: loop.iob.iob. AndroidAPS, Trio and OpenAPS: openaps.iob.iob (an object, or a list whose first entry is now). */
    fun parseIob(json: String): Double? {
        val trimmed = json.trim()
        val obj: JSONObject = when {
            trimmed.startsWith("[") -> JSONArray(trimmed).optJSONObject(0) ?: return null
            trimmed.startsWith("{") -> JSONObject(trimmed)
            else -> throw IllegalArgumentException("Invalid JSON")
        }
        val value: Any = (if (obj.has("glurooIob") && !obj.isNull("glurooIob")) obj.get("glurooIob") else null)
            ?: dig(obj, "loop", "iob", "iob") ?: dig(obj, "openaps", "iob", "iob") ?: return null
        val iob = value.toString().toDoubleOrNull() ?: throw IllegalArgumentException("IOB not a number")
        require(iob in -10.0..100.0) { "Implausible IOB" }
        return iob
    }

    private fun dig(obj: JSONObject, vararg keys: String): Any? {
        var at: Any? = obj
        for (key in keys) {
            if (at is JSONArray) at = if (at.length() > 0) at.opt(0) else null
            val map = at as? JSONObject ?: return null
            if (!map.has(key) || map.isNull(key)) return null
            at = map.get(key)
        }
        return if (at is JSONObject || at is JSONArray) null else at
    }

    private fun get(server: String, header: String, path: String, maxBytes: Int = 65536, timeoutMs: Int = 15_000): String {
        val base = validateServer(server)
        val credential = credential(header)
        val connection = URL(base + path).openConnection() as HttpURLConnection
        try {
            connection.requestMethod = "GET"
            connection.instanceFollowRedirects = false
            connection.useCaches = false
            connection.connectTimeout = 15_000
            connection.readTimeout = timeoutMs
            // An access token goes in the Authorization header, never the URL (server logs keep URLs).
            if (isToken(credential)) connection.setRequestProperty("Authorization", "Bearer " + credential.removePrefix(TOKEN_PREFIX))
            else connection.setRequestProperty("api-secret", credential)
            connection.setRequestProperty("Accept", "application/json")
            connection.setRequestProperty("User-Agent", USER_AGENT)
            val status = connection.responseCode
            if (status != 200) throw ApiException(status)
            connection.inputStream.use { input ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(8192)
                while (true) {
                    val n = input.read(buffer)
                    if (n < 0) break
                    out.write(buffer, 0, n)
                    if (out.size() > maxBytes) throw IllegalArgumentException("Response too large")
                }
                return out.toString("UTF-8")
            }
        } finally {
            connection.disconnect()
        }
    }
}

/** Request pacing, matching the PC overlay: one poll per CGM reading, never closer than 2 minutes, backing off on errors. */
class PollPolicy(var next: Long = 0, var lastAttempt: Long = 0, var failures: Int = 0, var unauthorized: Boolean = false, var authFailures: Int = 0) {
    companion object {
        const val MIN_GAP = 120_000L
        const val CGM_CYCLE = 315_000L
        /** Refused sign-ins (Dexcom Share) before N8 stops and asks for the login again; see the PC's PollPolicy.MaxAuthFailures. */
        const val MAX_AUTH_FAILURES = 4
    }
    fun canPoll(now: Long) = !unauthorized && now >= next && now - lastAttempt >= MIN_GAP
    fun begin(now: Long) { lastAttempt = now; next = now + MIN_GAP }
    /** A refused sign-in waits 15, 30, then 60 minutes; the fourth in a row stops. Returns the wait in minutes, or 0 when stopped. */
    fun authRefused(now: Long): Int {
        authFailures = minOf(authFailures + 1, MAX_AUTH_FAILURES)
        if (authFailures >= MAX_AUTH_FAILURES) { unauthorized = true; return 0 }
        val minutes = 15 shl (authFailures - 1)
        next = maxOf(next, now + minutes * 60_000L)
        return minutes
    }
    fun success(now: Long, newest: Long?) {
        failures = 0; authFailures = 0
        next = when {
            newest == null || now - newest > 15 * 60_000L -> lastAttempt + 300_000L
            else -> maxOf(lastAttempt + MIN_GAP, minOf(newest + CGM_CYCLE, now + 360_000L))
        }
    }
    fun fail(status: Int, now: Long) {
        if (status == 401 || status == 403) { unauthorized = true; return }
        if (status == 429) { next = (now / 86_400_000L + 1) * 86_400_000L; return }
        failures++
        next = now + minOf(900_000L, (120_000.0 * Math.pow(2.0, (failures - 1).toDouble())).toLong())
    }
}
