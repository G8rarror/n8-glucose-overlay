package com.n8.glucose

import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Mirrors the Dexcom Share checks in the Windows overlay's src/Verification.cs (ShareTests). Mocked; no Dexcom account contacted. */
class ShareTest {
    private val now = 1_800_000_000_000L
    private val account = "11111111-2222-3333-4444-555555555555"
    private val session = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
    private val login = Share.credential(" parent@example.com ", "pa:ss wörd")
    private val original = Share.transport

    @After fun restore() { Share.transport = original }

    private fun readings() = (0 until 12).joinToString(",", "[", "]") { k ->
        "{\"WT\":\"Date(${now - 60_000 - k * 300_000L})\",\"ST\":\"x\",\"DT\":\"Date(${now - k * 300_000L}-0500)\",\"Value\":${150 - 3 * k},\"Trend\":\"FortyFiveUp\"}"
    }

    @Test fun login() {
        assertEquals("parent@example.com" to "pa:ss wörd", Share.login(login))
        assertTrue(runCatching { Share.credential("", "x") }.isFailure)
        assertTrue(runCatching { Share.credential("a", "") }.isFailure)
        assertTrue(Share.isShare("dexcom-share:ous") && !Share.isShare("dexcom-share:eu") && !Share.isShare("https://x.ns.gluroo.com"))
        assertEquals("Dexcom Share", Gluroo.sourceName("dexcom-share:jp"))
    }

    @Test fun signInReadAndReuse() {
        val calls = ArrayList<String>()
        var expire = false
        Share.transport = { url, body ->
            assertTrue(url.startsWith("https://shareous1.dexcom.com/ShareWebServices/Services/"))
            assertFalse(url.contains("parent") || java.net.URLDecoder.decode(url, "UTF-8").contains("wörd"))
            val name = url.substringAfterLast('/').substringBefore('?')
            calls.add(name)
            when (name) {
                "AuthenticatePublisherAccount" -> {
                    assertTrue(body.contains("\"accountName\":\"parent@example.com\"") && body.contains("d89443d2-327c-4a6f-89e5-496bbb0317db"))
                    200 to "\"$account\""
                }
                "LoginPublisherAccountById" -> {
                    assertTrue(body.contains("\"accountId\":\"$account\"") && !body.contains("accountName"))
                    200 to "\"$session\""
                }
                else -> {
                    assertEquals("?sessionId=$session&minutes=1440&maxCount=${SensorQuality.READINGS_NEEDED}", url.substring(url.indexOf('?')))
                    if (expire) { expire = false; 500 to "{\"Code\":\"SessionIdNotFound\",\"Message\":\"x\"}" } else 200 to readings()
                }
            }
        }
        val client = Share.Client("ous", login, null)
        val r = client.latest(now)!!
        assertEquals(150, r.mgdl); assertEquals("FortyFiveUp", r.direction); assertEquals(now - 60_000, r.time)
        assertEquals(3.0, r.delta!!, 1e-9); assertTrue(r.forecast != null && !r.quality.flagged)
        assertEquals(account, client.accountId)
        assertEquals(listOf("AuthenticatePublisherAccount", "LoginPublisherAccountById", "ReadPublisherLatestGlucoseValues"), calls)
        calls.clear(); client.latest(now)
        assertEquals(listOf("ReadPublisherLatestGlucoseValues"), calls)
        calls.clear(); expire = true; client.latest(now)
        assertEquals(listOf("ReadPublisherLatestGlucoseValues", "LoginPublisherAccountById", "ReadPublisherLatestGlucoseValues"), calls)
        calls.clear(); Share.Client("ous", login, account.uppercase()).latest(now)
        assertEquals(listOf("LoginPublisherAccountById", "ReadPublisherLatestGlucoseValues"), calls)
    }

    @Test fun errors() {
        for (code in listOf("AccountPasswordInvalid", "SSO_AuthenticateMaxAttemptsExceeed", "ServiceUnavailable")) {
            Share.transport = { _, _ -> 500 to "{\"Code\":\"$code\",\"Message\":\"no\"}" }
            val e = runCatching { Share.Client("us", login, null).latest(now) }.exceptionOrNull() as ShareException
            assertEquals(code, e.code); assertEquals(code != "ServiceUnavailable", e.auth); assertEquals(code.contains("MaxAttempts"), e.locked)
        }
        Share.transport = { _, _ -> 200 to "\"00000000-0000-0000-0000-000000000000\"" }
        val client = Share.Client("us", login, null)
        assertTrue((runCatching { client.latest(now) }.exceptionOrNull() as ShareException).auth)
        assertNull(client.accountId)
    }

    @Test fun authBackoff() {
        val p = PollPolicy()
        assertEquals(listOf(15, 30, 60), listOf(p.authRefused(now), p.authRefused(now), p.authRefused(now)))
        assertFalse(p.unauthorized); assertEquals(now + 60 * 60_000L, p.next)
        assertEquals(0, p.authRefused(now)); assertTrue(p.unauthorized)
        val q = PollPolicy(); q.authRefused(now); q.success(now, now)
        assertEquals(0, q.authFailures)
    }

    @Test fun parse() {
        assertNull(Share.parse("[]", now))
        assertEquals("Flat", Share.parse("[{\"WT\":\"Date($now)\",\"Value\":120,\"Trend\":4}]", now)!!.direction)
        assertTrue(runCatching { Share.parse("[{\"WT\":\"soon\",\"Value\":120}]", now) }.isFailure)
        assertEquals(120, Share.parse("[{\"WT\":\"Date(${now + 600_000})\",\"Value\":99},{\"WT\":\"Date($now)\",\"Value\":120}]", now)!!.mgdl)
    }
}
