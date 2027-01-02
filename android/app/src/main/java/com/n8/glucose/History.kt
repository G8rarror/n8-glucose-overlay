package com.n8.glucose

import java.io.BufferedReader
import java.io.File
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.Instant

/**
 * CGM readings kept on this phone so the estimate can be fitted without a Nightscout or Gluroo site: every reading a poll
 * returns (Share or Nightscout), plus any imported Dexcom Clarity export. Time and mg/dL only, one line each, in app-private
 * storage; nothing else from any source is kept. Readings older than KEEP_DAYS are dropped. Same file format as Windows.
 */
class LocalHistory(private val file: File) {
    companion object {
        const val FILE_NAME = "cgm-history.csv"
        const val HEADER = "time_utc,mgdl"
        const val KEEP_DAYS = 90
        private const val DAY = 86_400_000L
    }

    private var rows: MutableList<Pair<Long, Int>>? = null
    private var lastTrim = 0L

    @Synchronized private fun load(): MutableList<Pair<Long, Int>> {
        rows?.let { return it }
        val list = ArrayList<Pair<Long, Int>>()
        try {
            if (file.exists()) file.forEachLine { line ->
                val p = line.split(',')
                if (p.size >= 2) {
                    val t = try { Instant.parse(p[0]).toEpochMilli() } catch (e: Exception) { null }
                    val g = p[1].trim().toIntOrNull()
                    if (t != null && g != null && g in 1..1000) list.add(t to g)
                }
            }
        } catch (e: Exception) { }
        return dedupe(list).also { rows = it }
    }

    private fun dedupe(source: List<Pair<Long, Int>>): MutableList<Pair<Long, Int>> {
        val d = ArrayList<Pair<Long, Int>>()
        for (r in source.sortedBy { it.first }) if (d.isEmpty() || r.first - d.last().first >= 30_000) d.add(r)
        return d
    }

    private fun line(r: Pair<Long, Int>) = Instant.ofEpochMilli(r.first / 1000 * 1000).toString() + "," + r.second

    private fun has(list: List<Pair<Long, Int>>, t: Long): Boolean {
        var lo = 0; var hi = list.size - 1
        while (lo <= hi) {
            val mid = (lo + hi) / 2
            val s = list[mid].first - t
            if (kotlin.math.abs(s) < 30_000) return true
            if (s < 0) lo = mid + 1 else hi = mid - 1
        }
        return false
    }

    /** Adds readings not already kept (same time within 30 seconds). Returns how many were new. Never throws. */
    @Synchronized fun merge(readings: List<Reading>?, now: Long): Int {
        if (readings == null) return 0
        return try {
            val kept = load()
            val cutoff = now - KEEP_DAYS * DAY
            val add = dedupe(readings.filter { it.mgdl in 1..1000 && it.time >= cutoff && it.time <= now + 120_000 && !has(kept, it.time) }.map { it.time to it.mgdl })
            val trim = now - lastTrim > DAY && kept.isNotEmpty() && kept[0].first < cutoff
            if (add.isEmpty() && !trim) return 0
            val append = !trim && file.exists() && (kept.isEmpty() || add[0].first > kept.last().first)
            var all = dedupe(kept + add)
            if (trim || !append) { all = all.filter { it.first >= cutoff }.toMutableList(); lastTrim = now }
            rows = all
            file.parentFile?.mkdirs()
            if (append) file.appendText(add.joinToString("") { line(it) + "\n" })
            else {
                val temporary = File(file.path + ".tmp")
                temporary.writeText(HEADER + "\n" + all.joinToString("") { line(it) + "\n" })
                if (!temporary.renameTo(file)) { file.delete(); temporary.renameTo(file) }
            }
            add.size
        } catch (e: Exception) { rows = null; 0 }
    }

    /** Kept readings since a time, oldest first. */
    @Synchronized fun since(t: Long): List<Reading> = load().filter { it.first >= t }.map { Reading(it.second, it.first, null) }

    @Synchronized fun newest(): Long? = load().lastOrNull()?.first

    /** Days covered by kept readings since a time (first to last); 0 when fewer than two. */
    @Synchronized fun days(t: Long): Double {
        val r = load().filter { it.first >= t }
        return if (r.size < 2) 0.0 else (r.last().first - r[0].first) / DAY.toDouble()
    }

    /**
     * Readings a poll should ask for: the usual few, or enough to fill the gap since the newest kept reading (at most 288: 24 hours,
     * all Share keeps). Used for Share and for Gluroo/Nightscout, so the history screens have no holes from screen-off time.
     */
    fun gapCount(now: Long): Int {
        val minutes = newest()?.let { (now - it) / 60_000.0 } ?: 1440.0
        val wanted = Math.ceil(minutes.coerceIn(0.0, 1440.0) / 5).toInt() + 2
        return wanted.coerceIn(SensorQuality.READINGS_NEEDED, 288)
    }
}

/**
 * Insulin on board as the site reported it, kept on this phone for the Insulin screen's chart: time and units only, one line each,
 * in app-private storage, at most one sample per IOB refresh (about every 10 minutes). Dropped after KEEP_DAYS; Forget deletes it.
 */
class IobLog(private val file: File) {
    companion object {
        const val FILE_NAME = "iob-history.csv"
        const val HEADER = "time_utc,iob"
        const val KEEP_DAYS = 90
        private const val DAY = 86_400_000L
    }

    private var rows: MutableList<Pair<Long, Double>>? = null
    private var lastTrim = 0L

    @Synchronized private fun load(): MutableList<Pair<Long, Double>> {
        rows?.let { return it }
        val list = ArrayList<Pair<Long, Double>>()
        try {
            if (file.exists()) file.forEachLine { line ->
                val p = line.split(',')
                if (p.size >= 2) {
                    val t = try { Instant.parse(p[0]).toEpochMilli() } catch (e: Exception) { null }
                    val u = p[1].trim().toDoubleOrNull()
                    if (t != null && u != null && u in -10.0..100.0) list.add(t to u)
                }
            }
        } catch (e: Exception) { }
        list.sortBy { it.first }
        return list.also { rows = it }
    }

    private fun line(r: Pair<Long, Double>) = Instant.ofEpochMilli(r.first / 1000 * 1000).toString() + "," + "%.2f".format(java.util.Locale.ROOT, r.second)

    /** Adds one sample (ignored when not newer than the last by a minute). Never throws. */
    @Synchronized fun add(time: Long, iob: Double, now: Long) {
        try {
            val kept = load()
            if (iob !in -10.0..100.0 || (kept.isNotEmpty() && time - kept.last().first < 60_000)) return
            kept.add(time to iob)
            val cutoff = now - KEEP_DAYS * DAY
            file.parentFile?.mkdirs()
            if (now - lastTrim > DAY && kept[0].first < cutoff) {
                lastTrim = now
                val all = kept.filter { it.first >= cutoff }.toMutableList()
                rows = all
                val temporary = File(file.path + ".tmp")
                temporary.writeText(HEADER + "\n" + all.joinToString("") { line(it) + "\n" })
                if (!temporary.renameTo(file)) { file.delete(); temporary.renameTo(file) }
            } else if (!file.exists()) file.writeText(HEADER + "\n" + line(time to iob) + "\n")
            else file.appendText(line(time to iob) + "\n")
        } catch (e: Exception) { rows = null }
    }

    /** Samples since a time, oldest first. */
    @Synchronized fun since(t: Long): List<Pair<Long, Double>> = load().filter { it.first >= t }

    @Synchronized fun oldest(): Long? = load().firstOrNull()?.first
}

/**
 * Reads glucose readings from a Dexcom Clarity CSV export. Only the timestamp, event type and glucose value columns are read,
 * and only EGV rows kept; patient, device and transmitter columns and the name/date-of-birth rows are never read or stored.
 * Clarity times are local wall-clock times; they are converted with the given zone, which handles daylight saving.
 */
object ClarityImport {
    class Result(val readings: List<Reading>, val skipped: Int, val mmol: Boolean)

    private val FORMATS = listOf(DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss"), DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss"))

    /** Throws IllegalArgumentException when the file is not a Clarity export this can read. */
    fun parse(reader: BufferedReader, zone: ZoneId): Result {
        val first = reader.readLine() ?: throw IllegalArgumentException("The file is empty.")
        val header = split(first.trimStart('\uFEFF'))
        val ts = header.indexOfFirst { it.startsWith("Timestamp", ignoreCase = true) }
        val type = header.indexOfFirst { it.equals("Event Type", ignoreCase = true) }
        val mg = header.indexOfFirst { it.startsWith("Glucose Value (mg/dL)", ignoreCase = true) }
        val mm = header.indexOfFirst { it.startsWith("Glucose Value (mmol/L)", ignoreCase = true) }
        if (ts < 0 || type < 0 || (mg < 0 && mm < 0)) throw IllegalArgumentException("This is not a Dexcom Clarity CSV export (expected Timestamp, Event Type and Glucose Value columns).")
        val mmol = mg < 0
        val value = if (mg >= 0) mg else mm
        val need = maxOf(ts, type, value)
        val out = ArrayList<Reading>(); var skipped = 0
        while (true) {
            val line = reader.readLine() ?: break
            val f = split(line)
            if (f.size <= need || !f[type].equals("EGV", ignoreCase = true)) continue
            val local = FORMATS.firstNotNullOfOrNull { fmt -> try { LocalDateTime.parse(f[ts], fmt) } catch (e: Exception) { null } }
            val v = f[value].toDoubleOrNull() // "High"/"Low" readings have no number.
            if (local == null || v == null) { skipped++; continue }
            val mgdl = Math.round(if (mmol) v * 18.0182 else v).toInt()
            if (mgdl !in 1..1000) { skipped++; continue }
            // The repeated hour when clocks go back is ambiguous; standard time (the later offset) is assumed, as on Windows.
            val zoned = local.atZone(zone).withLaterOffsetAtOverlap()
            if (zoned.toLocalDateTime() != local) { skipped++; continue } // inside a skipped hour
            out.add(Reading(mgdl, zoned.toInstant().toEpochMilli(), null))
        }
        return Result(out, skipped, mmol)
    }

    /** Whole hours to add to imported times so they line up with readings already kept; 0 without enough overlap or when 0 fits best. */
    fun offsetHours(imported: List<Reading>, kept: List<Reading>): Int {
        if (kept.size < 50 || imported.size < 50) return 0
        val sorted = kept.sortedBy { it.time }
        val times = LongArray(sorted.size) { sorted[it].time }
        var best = 0; var bestHits = -1; var zeroHits = 0
        for (h in -14..14) {
            var hits = 0
            for (r in imported) {
                val t = r.time + h * 3_600_000L
                var i = java.util.Arrays.binarySearch(times, t)
                if (i < 0) i = -i - 1
                for (k in maxOf(0, i - 1)..minOf(times.size - 1, i))
                    if (kotlin.math.abs(times[k] - t) <= 150_000 && sorted[k].mgdl == r.mgdl) { hits++; break }
            }
            if (h == 0) zeroHits = hits
            if (hits > bestHits) { best = h; bestHits = hits }
        }
        return if (best != 0 && bestHits >= 20 && bestHits > 2 * zeroHits) best else 0
    }

    /** Splits one CSV line, honouring double quotes. */
    fun split(line: String): List<String> {
        val fields = ArrayList<String>(); val b = StringBuilder(); var quoted = false; var i = 0
        while (i < line.length) {
            val c = line[i]
            if (quoted) {
                if (c == '"' && i + 1 < line.length && line[i + 1] == '"') { b.append('"'); i++ }
                else if (c == '"') quoted = false else b.append(c)
            } else if (c == '"') quoted = true
            else if (c == ',') { fields.add(b.toString().trim()); b.setLength(0) }
            else b.append(c)
            i++
        }
        fields.add(b.toString().trim())
        return fields
    }
}
