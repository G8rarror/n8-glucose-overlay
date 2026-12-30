package com.n8.glucose

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.BufferedReader
import java.io.File
import java.io.StringReader
import java.time.Instant
import java.time.ZoneId

/** Mirrors HistoryTests in the Windows overlay's src/Verification.cs: kept readings, Clarity import, refit schedule and decision. Synthetic data only. */
class HistoryTest {
    private val now = Instant.parse("2026-12-30T12:00:00Z").toEpochMilli()
    private val day = 86_400_000L

    private fun temp(): File = File.createTempFile("n8-history", ".csv").also { it.delete(); it.deleteOnExit() }

    @Test fun mergeKeepsTimeAndValueOnly() {
        val file = temp()
        val h = LocalHistory(file)
        assertEquals(0.0, h.days(0), 0.0)
        assertEquals(288, h.shareCount(now))
        val first = (0 until 12).map { Reading(120 + it, now - (11 - it) * 300_000L, "Flat") }
        assertEquals(12, h.merge(first, now))
        assertEquals(0, h.merge(first.map { Reading(it.mgdl, it.time + 10_000, null) }, now)) // same times within 30 s
        assertEquals(1, h.merge(listOf(Reading(140, now + 300_000, null)), now + 300_000))
        assertEquals(now + 300_000, h.newest())
        assertEquals(SensorQuality.READINGS_NEEDED, h.shareCount(now + 300_000))
        assertEquals(26, h.shareCount(now + 300_000 + 2 * 3_600_000L)) // 2 h gap: 24 + 2
        assertEquals(0, h.merge(null, now))
        assertEquals(0, h.merge(listOf(Reading(0, now, null), Reading(1200, now + 1, null)), now)) // implausible values
        assertEquals(0, h.merge(listOf(Reading(100, now - 91 * day, null)), now)) // older than KEEP_DAYS

        val lines = file.readLines()
        assertEquals(LocalHistory.HEADER, lines[0])
        assertEquals(14, lines.size)
        assertTrue(lines.drop(1).all { Regex("""\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ,\d+""").matches(it) })

        val reopened = LocalHistory(file)
        assertEquals(13, reopened.since(0).size)
        assertEquals(1, reopened.since(now + 1).size)

        // An older reading forces a rewrite in time order.
        assertEquals(1, reopened.merge(listOf(Reading(99, now - day, null)), now + 300_000))
        val again = LocalHistory(file).since(0)
        assertEquals(14, again.size)
        assertEquals(99, again[0].mgdl)
        assertEquals(1.0 + 300_000.0 / day, LocalHistory(file).days(0), 1e-9)
    }

    @Test fun damagedLinesSkipped() {
        val file = temp()
        file.writeText(LocalHistory.HEADER + "\nnot a line\n2026-12-30T11:00:00Z,abc\n2026-12-30T11:05:00Z,120\n")
        val h = LocalHistory(file)
        assertEquals(1, h.since(0).size)
    }

    private fun clarity(rows: String, unit: String = "mg/dL") = BufferedReader(StringReader(
        "\uFEFFIndex,Timestamp (YYYY-MM-DDThh:mm:ss),Event Type,Event Subtype,Patient Info,Device Info,Source Device ID,Glucose Value ($unit),Insulin Value (u),Carb Value (grams),Duration (hh:mm:ss),Glucose Rate of Change ($unit/min),Transmitter Time (Long Integer),Transmitter ID\n" +
        "1,,FirstName,,Test,,,,,,,,,\n2,,Device,,,\"Mobile, App\",x,,,,,,,\n" + rows))

    @Test fun clarityConvertsLocalTimesWithDaylightSaving() {
        val zone = ZoneId.of("America/New_York")
        val r = ClarityImport.parse(clarity(
            "3,2026-10-31T23:55:00,EGV,,,,iOS G7,110,,,,,0,\n" +
            "4,2026-11-01T01:30:00,EGV,,,,iOS G7,111,,,,,0,\n" + // repeated hour: standard time assumed
            "5,2026-11-02 08:00:00,EGV,,,,iOS G7,High,,,,,0,\n" +
            "6,2026-11-02T08:05:00,Calibration,,,,iOS G7,150,,,,,0,\n" +
            "7,2026-11-02T08:10:00,EGV,,,,iOS G7,112,,,,,0,\n"), zone)
        assertFalse(r.mmol)
        assertEquals(1, r.skipped)
        assertEquals(3, r.readings.size)
        assertEquals(Instant.parse("2026-11-01T03:55:00Z").toEpochMilli(), r.readings[0].time)
        assertEquals(Instant.parse("2026-11-01T06:30:00Z").toEpochMilli(), r.readings[1].time)
        assertEquals(Instant.parse("2026-11-02T13:10:00Z").toEpochMilli(), r.readings[2].time)
        assertNull(r.readings[0].direction)
    }

    @Test fun clarityMmolAndRejection() {
        val r = ClarityImport.parse(clarity("3,2026-12-01T08:00:00,EGV,,,,x,6.1,,,,,0,\n", "mmol/L"), ZoneId.of("UTC"))
        assertTrue(r.mmol)
        assertEquals(110, r.readings[0].mgdl)
        assertTrue(runCatching { ClarityImport.parse(BufferedReader(StringReader("time,value\n1,2\n")), ZoneId.of("UTC")) }.isFailure)
        assertTrue(runCatching { ClarityImport.parse(BufferedReader(StringReader("")), ZoneId.of("UTC")) }.isFailure)
        assertEquals(listOf("a", "b, c", "d\"e", ""), ClarityImport.split("a,\"b, c\",\"d\"\"e\","))
    }

    @Test fun clarityOffsetFound() {
        val kept = (0 until 200).map { Reading(100 + (it * 7) % 90, now - it * 300_000L, null) }
        assertEquals(0, ClarityImport.offsetHours(kept, kept))
        val shifted = kept.map { Reading(it.mgdl, it.time - 3 * 3_600_000L, null) }
        assertEquals(3, ClarityImport.offsetHours(shifted, kept))
        assertEquals(0, ClarityImport.offsetHours(shifted, kept.take(40))) // too little overlap
    }

    @Test fun refitSchedule() {
        assertTrue(ModelFitter.refitDue(now, null, null))
        assertFalse(ModelFitter.refitDue(now, null, now - day / 2))
        assertTrue(ModelFitter.refitDue(now, null, now - day))
        assertFalse(ModelFitter.refitDue(now, now - 6 * day, null))
        assertTrue(ModelFitter.refitDue(now, now - 7 * day, null))
        assertFalse(ModelFitter.refitDue(now, now - 30 * day, now - 2 * day))
    }

    private fun model(fitted: Double, damped: Double, short: Boolean = true) = FittedModel(
        DoubleArray(LearnedEstimate.FEATURE_COUNT) { 0.1 }, DoubleArray(4) { -10.0 }, DoubleArray(4) { 10.0 }, "2026-12-01T00:00:00Z", 30.0, 8000,
        fitted, damped, damped + 1, 4, 80, if (short) emptyList() else null)

    private fun result(model: FittedModel?, usable: Boolean, currentMiss: Double?) =
        ModelFitter.Result().apply { this.model = model; this.usable = usable; this.currentMiss = currentMiss }

    @Test fun decide() {
        assertEquals(ModelFitter.AutoAction.KEEP, ModelFitter.decide(null, null))
        assertEquals(ModelFitter.AutoAction.USE, ModelFitter.decide(result(model(15.0, 16.5), true, null), null))
        val current = model(15.0, 16.5)
        assertEquals(ModelFitter.AutoAction.USE, ModelFitter.decide(result(model(15.0, 16.5), true, 15.0), current))
        assertEquals(ModelFitter.AutoAction.KEEP, ModelFitter.decide(result(model(15.3, 16.5), true, 15.0), current))
        assertEquals(ModelFitter.AutoAction.REVERT, ModelFitter.decide(result(model(16.8, 16.5), false, 16.9), current))
        assertEquals(ModelFitter.AutoAction.KEEP, ModelFitter.decide(result(model(16.8, 16.5), false, 16.0), current))
    }
}
