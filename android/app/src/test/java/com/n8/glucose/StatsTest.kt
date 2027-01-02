package com.n8.glucose

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant
import java.time.ZoneId

class StatsTest {
    private val start = Instant.parse("2026-10-15T00:00:00Z").toEpochMilli()
    private val min = 60_000L
    private fun series(vararg mgdl: Int) = mgdl.mapIndexed { i, g -> Reading(g, start + i * 5 * min, null) }

    @Test fun rangeFractionsMeanAndGmi() {
        val r = series(50, 65, 100, 150, 200, 300, 120, 110, 100, 90)
        val s = Stats.range(r, start, start + 45 * min)!!
        assertEquals(10, s.count)
        assertEquals(0.1, s.veryLow, 1e-9); assertEquals(0.1, s.low, 1e-9); assertEquals(0.6, s.inRange, 1e-9)
        assertEquals(0.1, s.high, 1e-9); assertEquals(0.1, s.veryHigh, 1e-9)
        assertEquals(128.5, s.mean, 1e-9)
        assertEquals(3.31 + 0.02392 * 128.5, s.gmi, 1e-9)
        assertNull(Stats.range(emptyList(), start, start + min))
        assertEquals(7.0, Stats.gmi(154.0), 0.01) // ~154 mg/dL is about 7% by the GMI formula
    }

    @Test fun lowEpisodesNeedFifteenMinutes() {
        // 3 readings below 70 spanning 10 minutes: not an episode. 4 spanning 15: one.
        assertEquals(0, Stats.lowEpisodes(series(100, 65, 64, 66, 100)))
        assertEquals(1, Stats.lowEpisodes(series(100, 65, 64, 66, 62, 100, 65, 100)))
        assertEquals(2, Stats.lowEpisodes(series(65, 64, 66, 62, 100, 60, 60, 60, 60, 60)))
        // A gap breaks the episode.
        val gap = listOf(Reading(65, start, null), Reading(64, start + 5 * min, null), Reading(60, start + 40 * min, null), Reading(60, start + 45 * min, null))
        assertEquals(0, Stats.lowEpisodes(gap))
    }

    @Test fun patternGroupsByLocalTime() {
        val zone = ZoneId.of("UTC")
        val readings = (0 until 10).flatMap { day -> (0 until 6).map { k -> Reading(100 + k * 10, start + day * 86_400_000L + k * 5 * min, null) } }
        val bins = Stats.pattern(readings, zone)
        assertEquals(48, bins.size)
        val first = bins[0]!!
        assertEquals(15, first.minute)
        assertEquals(125.0, first.p50, 1e-9)
        assertTrue(first.p10 <= first.p25 && first.p25 <= first.p50 && first.p50 <= first.p75 && first.p75 <= first.p90)
        assertNull(bins[1])
    }

    @Test fun accuracyScoresSteadyRiseAndBeatsNoChange() {
        val r = (0 until 60).map { Reading(100 + it * 3, start + it * 5 * min, null) }
        val acc = Stats.accuracy(r, 20, null)
        assertNotNull(acc)
        assertTrue(acc!!.count > 30)
        assertEquals(12.0, acc.noChangeMiss, 1e-9)
        assertTrue("estimate ${acc.miss} should beat no-change ${acc.noChangeMiss}", acc.miss < acc.noChangeMiss)
        assertNull(Stats.accuracy(r.take(3), 20, null))
    }

    @Test fun iobLogAppendsTrimsAndIgnoresDuplicates() {
        val f = File.createTempFile("iob", ".csv"); f.delete()
        try {
            val log = IobLog(f)
            log.add(start, 1.25, start)
            log.add(start + 30_000, 1.3, start + 30_000) // under a minute later: ignored
            log.add(start + 10 * min, 0.8, start + 10 * min)
            log.add(start + 20 * min, 150.0, start + 20 * min) // implausible: ignored
            assertEquals(listOf(start to 1.25, start + 10 * min to 0.8), log.since(0))
            val reread = IobLog(f)
            assertEquals(2, reread.since(0).size)
            assertEquals(start, reread.oldest())
            // Over 90 days later the old samples are dropped.
            val later = start + 91 * 86_400_000L
            reread.add(later, 0.5, later)
            assertEquals(listOf(later to 0.5), IobLog(f).since(0))
        } finally { f.delete(); File(f.path + ".tmp").delete() }
    }
}
