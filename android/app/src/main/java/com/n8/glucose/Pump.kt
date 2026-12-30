package com.n8.glucose

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import org.json.JSONArray
import java.time.LocalDateTime
import java.time.OffsetDateTime
import java.time.ZoneOffset
import java.util.Calendar

/**
 * "Pump data late" notice: says once when no new pump data has reached the Nightscout site for a while, so insulin on board is
 * not silently out of date. A notification, not an alarm; it says nothing about dosing. Same rules as PumpAlert in the PC overlay
 * (src/Insulin.cs; keep in step). The phone only sees the approximate age (newest pump treatment on the site), which runs up to
 * ~30 minutes older than the truth because steady basal records are that far apart, so it always adds APPROX_EXTRA minutes.
 */
object PumpAlert {
    const val DEFAULT_MINUTES = 90
    val CHOICES = listOf(90, 120, 180)
    const val APPROX_EXTRA = 30
    const val NIGHT_START = 22
    const val NIGHT_END = 7
    /** The pump time must have been read successfully this recently, so a failed refresh never reads as late pump data. */
    const val CHECKED_WITHIN_MS = 20 * 60_000L

    fun isNight(localHour: Int) = localHour >= NIGHT_START || localHour < NIGHT_END
    fun limit(minutes: Int, approx: Boolean) = minutes + if (approx) APPROX_EXTRA else 0

    /**
     * Minutes since the newest pump data when the notice should show now (else null), and the new "told" state. Shows once per
     * late spell: rearms when the age drops below the limit (new data) or the notice is off. Overnight (unless atNight) it waits,
     * then shows at 07:00 if still late. checkedAt: when the pump time was last read successfully; connected: polling is working.
     */
    fun check(now: Long, localHour: Int, pumpTime: Long?, approx: Boolean, checkedAt: Long?, connected: Boolean, minutes: Int, atNight: Boolean, told: Boolean): Pair<Int?, Boolean> {
        if (minutes <= 0 || pumpTime == null) return null to false
        val age = (now - pumpTime) / 60_000.0
        if (age < limit(minutes, approx)) return null to false
        if (told || !connected || checkedAt == null || now - checkedAt > CHECKED_WITHIN_MS) return null to told
        if (!atNight && isNight(localHour)) return null to false
        return age.toInt() to true
    }

    fun message(ageMinutes: Int, approx: Boolean): String {
        val age = if (ageMinutes >= 60) "${ageMinutes / 60} h ${ageMinutes % 60} m" else "$ageMinutes m"
        return "No new pump data for " + (if (approx) "about " else "") + age + ", so insulin on board may be missing recent doses. " +
            "Check that the pump's phone app (for Tandem, the Mobi or t:slim app) is open and connected."
    }

    /**
     * Time of the newest pump-sourced basal or bolus in a Nightscout treatments list, or null. Hand-entered records are not pump
     * data; times more than 2 minutes ahead are ignored. Same rules as PumpSync.NewestPumpTreatment on the PC.
     */
    fun newestPumpTreatment(json: String, now: Long): Long? {
        val records = try { JSONArray(json.trim()) } catch (e: Exception) { throw IllegalArgumentException("Expected a JSON array") }
        var best: Long? = null
        for (i in 0 until records.length()) {
            val record = records.optJSONObject(i) ?: continue
            val type = record.optString("eventType", "")
            if (!type.contains("Basal", true) && !type.contains("Bolus", true)) continue
            val by = record.optString("enteredBy", "")
            if (by != "System" && !by.contains("tconnectsync", true) && !by.contains("Tandem", true)) continue
            val t = parseTime(record.optString("created_at", "")) ?: continue
            if (t > now + 120_000L) continue
            if (best == null || t > best) best = t
        }
        return best
    }

    /** ISO 8601 with an offset, or without one (taken as UTC, as the PC does). */
    private fun parseTime(text: String): Long? {
        if (text.isEmpty()) return null
        return try { OffsetDateTime.parse(text).toInstant().toEpochMilli() }
        catch (e: Exception) { try { LocalDateTime.parse(text).toInstant(ZoneOffset.UTC).toEpochMilli() } catch (e2: Exception) { null } }
    }
}

/** Posts or clears the "Pump data late" notification from the saved pump check. Separate channel from the silent glucose one. */
object PumpNotice {
    const val CHANNEL = "pump"
    const val NOTIFICATION_ID = 2

    /** Whether the notice applies at all: turned on, a Nightscout site (Share has no pump data), and the app running. */
    fun active(c: Context): Boolean {
        val server = Store.server(c)
        return Store.pumpAlertMinutes(c) > 0 && server != null && !Share.isShare(server) && Store.header(c) != null && Store.enabled(c)
    }

    fun evaluate(c: Context, connected: Boolean) {
        val manager = c.getSystemService(NotificationManager::class.java)
        if (!active(c)) { Store.savePumpTold(c, false); manager.cancel(NOTIFICATION_ID); return }
        val now = System.currentTimeMillis()
        val pumpTime = Store.pumpTime(c)
        val (age, told) = PumpAlert.check(now, Calendar.getInstance().get(Calendar.HOUR_OF_DAY), pumpTime, true, Store.pumpChecked(c),
            connected, Store.pumpAlertMinutes(c), Store.pumpAlertAtNight(c), Store.pumpTold(c))
        Store.savePumpTold(c, told)
        // New pump data clears it; otherwise a shown notice stays until swiped away.
        if (pumpTime != null && (now - pumpTime) / 60_000.0 < PumpAlert.limit(Store.pumpAlertMinutes(c), true)) manager.cancel(NOTIFICATION_ID)
        if (age == null) return
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "Pump data late", NotificationManager.IMPORTANCE_DEFAULT).apply {
            description = "Says once when no new pump data has reached the site for a while, so insulin on board may be out of date. Not an alarm."
        })
        val open = PendingIntent.getActivity(c, 0, Intent(c, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val text = PumpAlert.message(age, true)
        manager.notify(NOTIFICATION_ID, Notification.Builder(c, CHANNEL)
            .setSmallIcon(R.drawable.ic_stat)
            .setContentTitle("Pump data late")
            .setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text))
            .setCategory(Notification.CATEGORY_STATUS)
            .setAutoCancel(true)
            .setContentIntent(open)
            .build())
    }

    fun clear(c: Context) {
        Store.savePumpTold(c, false)
        c.getSystemService(NotificationManager::class.java).cancel(NOTIFICATION_ID)
    }
}

/**
 * Checks the pump data age about every 30 minutes while the screen is off, when the service does not poll. One small GET
 * (treatments, 5 records); skipped when the service checked recently. Not persisted across reboots; the service schedules it.
 */
class PumpCheckJob : JobService() {
    companion object {
        private const val JOB_ID = 2
        private const val PERIOD_MS = 30 * 60_000L
        private const val RECENT_MS = 25 * 60_000L

        fun schedule(c: Context) {
            val scheduler = c.getSystemService(JobScheduler::class.java)
            if (!PumpNotice.active(c)) { scheduler.cancel(JOB_ID); return }
            if (scheduler.getPendingJob(JOB_ID) != null) return
            scheduler.schedule(JobInfo.Builder(JOB_ID, ComponentName(c, PumpCheckJob::class.java))
                .setPeriodic(PERIOD_MS)
                .setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
                .build())
        }

        fun cancel(c: Context) = c.getSystemService(JobScheduler::class.java).cancel(JOB_ID)
    }

    override fun onStartJob(params: JobParameters): Boolean {
        val c = applicationContext
        if (!PumpNotice.active(c)) { cancel(c); PumpNotice.clear(c); return false }
        val policy = Store.loadPolicy(c)
        val checked = Store.pumpChecked(c)
        if (policy.unauthorized || (checked != null && System.currentTimeMillis() - checked < RECENT_MS)) return false
        Thread {
            val server = Store.server(c); val header = Store.header(c)
            var ok = false
            if (server != null && header != null) {
                try {
                    val now = System.currentTimeMillis()
                    Store.savePumpCheck(c, Gluroo.pumpTime(server, header, now), System.currentTimeMillis())
                    ok = true
                } catch (e: Exception) { /* a failed check never reads as late pump data */ }
            }
            try { PumpNotice.evaluate(c, ok) } catch (e: Exception) { }
            jobFinished(params, false)
        }.start()
        return true
    }

    override fun onStopJob(params: JobParameters): Boolean = false
}
