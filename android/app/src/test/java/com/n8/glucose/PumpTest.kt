package com.n8.glucose

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** Mirrors the "Pump notice" checks in the Windows overlay's src/Verification.cs. */
class PumpTest {
    private val now = Instant.parse("2026-10-15T18:00:00Z").toEpochMilli()
    private val min = 60_000L

    @Test fun newestPumpTreatmentIgnoresHandEnteredAndFuture() {
        val json = "[{\"eventType\":\"Carb Correction\",\"created_at\":\"2026-10-15T17:58:00Z\",\"enteredBy\":\"parent\"}," +
            "{\"eventType\":\"Correction Bolus\",\"created_at\":\"2026-10-15T17:59:00Z\",\"enteredBy\":\"parent\"}," +
            "{\"eventType\":\"Temp Basal\",\"created_at\":\"2026-10-15T18:30:00Z\",\"enteredBy\":\"System\"}," +
            "{\"eventType\":\"Temp Basal\",\"created_at\":\"2026-10-15T17:38:50.000Z\",\"enteredBy\":\"System\"}," +
            "{\"eventType\":\"Combo Bolus\",\"created_at\":\"2026-10-15T17:20:00Z\",\"enteredBy\":\"tconnectsync\"}]"
        assertEquals(Instant.parse("2026-10-15T17:38:50Z").toEpochMilli(), PumpAlert.newestPumpTreatment(json, now))
        assertNull(PumpAlert.newestPumpTreatment("[]", now))
        assertEquals(Instant.parse("2026-10-15T17:00:00Z").toEpochMilli(),
            PumpAlert.newestPumpTreatment("[{\"eventType\":\"Bolus\",\"created_at\":\"2026-10-15T17:00:00\",\"enteredBy\":\"Tandem\"}]", now))
        try { PumpAlert.newestPumpTreatment("{}", now); throw AssertionError("expected failure") } catch (e: IllegalArgumentException) { }
    }

    @Test fun limitsAndNight() {
        assertEquals(90, PumpAlert.limit(90, false))
        assertEquals(120, PumpAlert.limit(90, true))
        assertTrue(PumpAlert.isNight(22)); assertTrue(PumpAlert.isNight(6)); assertFalse(PumpAlert.isNight(7)); assertFalse(PumpAlert.isNight(21))
    }

    @Test fun showsOncePerLateSpell() {
        val pump = now - 125 * min
        val (age, told) = PumpAlert.check(now, 12, pump, true, now - min, true, 90, false, false)
        assertEquals(125, age); assertTrue(told)
        assertNull(PumpAlert.check(now, 12, pump, true, now - min, true, 90, false, told).first)
        // New data rearms.
        val (_, rearmed) = PumpAlert.check(now, 12, now - 10 * min, true, now - min, true, 90, false, told)
        assertFalse(rearmed)
        assertEquals(125, PumpAlert.check(now, 12, pump, true, now - min, true, 90, false, rearmed).first)
    }

    @Test fun approximateAgeWaitsLonger() {
        assertNull(PumpAlert.check(now, 12, now - 100 * min, true, now - min, true, 90, false, false).first)
        assertEquals(100, PumpAlert.check(now, 12, now - 100 * min, false, now - min, true, 90, false, false).first)
    }

    @Test fun neverShowsOnFailedOrStaleCheck() {
        val pump = now - 200 * min
        assertNull(PumpAlert.check(now, 12, pump, true, now - min, false, 90, false, false).first)
        assertNull(PumpAlert.check(now, 12, pump, true, now - 21 * min, true, 90, false, false).first)
        assertNull(PumpAlert.check(now, 12, pump, true, null, true, 90, false, false).first)
        assertNull(PumpAlert.check(now, 12, null, true, now - min, true, 90, false, false).first)
        assertNull(PumpAlert.check(now, 12, pump, true, now - min, true, -1, false, false).first)
        assertFalse(PumpAlert.check(now, 12, pump, true, now - min, true, -1, false, true).second)
    }

    @Test fun heldOvernightUnlessAsked() {
        val pump = now - 200 * min
        val (night, told) = PumpAlert.check(now, 23, pump, true, now - min, true, 90, false, false)
        assertNull(night); assertFalse(told)
        assertEquals(200, PumpAlert.check(now, 7, pump, true, now - min, true, 90, false, told).first)
        assertEquals(200, PumpAlert.check(now, 23, pump, true, now - min, true, 90, true, false).first)
    }

    @Test fun messageHasNoDosingAdvice() {
        val text = PumpAlert.message(125, true)
        assertTrue(text.startsWith("No new pump data for about 2 h 5 m,"))
        assertTrue(PumpAlert.message(45, false).startsWith("No new pump data for 45 m,"))
        for (word in listOf("dose ", "bolus", "units", "give", "take")) assertFalse(word, text.lowercase().contains(word))
    }
}
