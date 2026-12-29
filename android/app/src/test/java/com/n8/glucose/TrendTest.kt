package com.n8.glucose

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/** Mirrors the forecast checks in the Windows overlay's src/Verification.cs, so both apps agree. */
class TrendTest {
    private val now = 1_800_000_000_000L
    private fun series(values: IntArray, stepMinutes: Int): String =
        values.mapIndexed { i, v -> "{\"sgv\":$v,\"date\":${now - i * stepMinutes * 60_000L}}" }.joinToString(",", "[", "]")
    private fun parse(vararg values: Int) = Reading.parse(series(values, 5), now)!!

    /** The estimate checks use the developer's reference fit, as the PC self-test does; without a fit everyone sees the damped trend. */
    @Before fun useReferenceFit() { LearnedEstimate.current = LearnedEstimate.REFERENCE }

    @Test fun withoutFitTheDampedTrendIsShown() {
        LearnedEstimate.current = null
        assertTrue(parse(260, 260, 260, 260, 260, 260).forecast!! > 259)
    }

    /** Same generator as Verification.Synthetic on the PC. */
    private fun synthetic(days: Int): List<Reading> {
        val list = ArrayList<Reading>()
        var s = 12345UL
        fun next(): Double { s = s * 6364136223846793005UL + 1442695040888963407UL; return (s shr 11).toDouble() / 9007199254740992.0 - 0.5 }
        var g = 120.0; var v = 0.0
        val t0 = 1_767_225_600_000L // 2026-01-01T00:00Z
        for (i in 0 until days * 288) {
            v = 0.9 * v + 0.6 * next() - 0.002 * (g - 130)
            g = maxOf(45.0, minOf(380.0, g + 5 * v))
            list.add(Reading(Math.floor(g + 6 * next() + 0.5).toInt(), t0 + 300_000L * i, null))
        }
        return list
    }

    @Test fun fitMatchesPc() {
        val r = ModelFitter.fit(synthetic(21))
        val m = r.model!!
        // Exact numbers from the Windows build's self-test (build/verification/synthetic-fit.txt), so a fit on either device agrees.
        val pc = doubleArrayOf(1.5950, 15.6769, 0.8766, -4.7283, -2.7373, -13.6644, 17.6070, -2.7595)
        for (i in pc.indices) assertEquals(pc[i], m.coefficients[i], 2e-4)
        val edges = doubleArrayOf(-7.6, -7.2, -7.1, -7.5, 7.6, 7.1, 8.1, 7.5)
        for (b in 0 until 4) { assertEquals(edges[b], m.low10[b], 0.051); assertEquals(edges[4 + b], m.high90[b], 0.051) }
        assertEquals(6042, r.samples)
        assertEquals(4.68, m.fittedMiss, 0.011); assertEquals(5.15, m.dampedMiss, 0.011); assertEquals(4, m.weeksBetter)
        val short = ModelFitter.fit(synthetic(10))
        assertTrue(!short.usable && short.reason!!.startsWith("Not enough history"))
        val back = FittedModel.fromJson(LearnedEstimate.REFERENCE.toJson())!!
        assertEquals(LearnedEstimate.REFERENCE.coefficients[1], back.coefficients[1], 0.0)
        assertNull(FittedModel.fromJson("{\"coefficients\":[1,2]}"))
        assertNotNull(back.fittedMillis())
    }

    @Test fun steadyRiseIsDampedWithRange() {
        val r = parse(130, 120, 110, 100, 90, 80)
        assertEquals(10.0, r.delta!!, 1e-9)
        assertTrue(r.forecast!! > 145 && r.forecast!! < 170)
        assertTrue(r.forecastLow!! < r.forecast!! && r.forecast!! < r.forecastHigh!! && r.forecastHigh!! - r.forecastLow!! < 90)
        assertTrue(r.rate!! > 1.6 && r.rate!! < 2.2)
        assertEquals("+10 / 5m", Format.delta(r, false))
        assertTrue(Format.estimate(r, true)!!.contains("–"))
        assertTrue(Regex("^est\\. ~\\d+ \\(\\d+–\\d+\\) in 20m$").matches(Format.estimate(r, false)!!))
    }

    @Test fun fallingBelowRange() {
        val r = parse(60, 75, 90, 105, 120)
        assertTrue(Format.estimate(r, false)!!.startsWith("est. <40"))
        assertNull(r.lowInMinutes)
    }

    @Test fun noisyIsFlagged() {
        val r = parse(100, 140, 95, 135)
        assertNull(r.forecast); assertTrue(r.noisy)
        // A step of 40 is also a sudden step, and that more specific reason is shown.
        assertEquals("est. paused · sudden −40 step", Format.estimate(r, false))
        val rough = parse(100, 135, 98, 133, 97)
        assertTrue(rough.noisy && !rough.quality.flagged)
        assertEquals("est. — noisy readings", Format.estimate(rough, false))
    }

    @Test fun easingFallIsNotNoise() {
        val r = parse(100, 104, 112, 124, 138, 154)
        assertTrue(!r.noisy && r.forecast!! > 70 && r.forecast!! < 100)
        // Uneven fall (repeated values, then catch-up jumps): estimate kept; rough readings widen the range.
        val uneven = parse(100, 100, 111, 111, 128, 150)
        assertTrue(!uneven.noisy && uneven.forecast != null)
        val w = Reading.parse(series(intArrayOf(100, 100, 111, 111, 128, 150), 5), now)!!
        val window = listOf(100, 100, 111, 111, 128, 150).mapIndexed { i, v -> Reading(v, now - i * 300_000L, null) }
        val (m1, l1, h1) = LearnedEstimate.estimate(LearnedEstimate.REFERENCE, window, -2.0, 1.0)
        val (m4, l4, h4) = LearnedEstimate.estimate(LearnedEstimate.REFERENCE, window, -2.0, 4.0)
        assertTrue(w.forecast != null && m1 == m4 && h4 - l4 > 1.9 * (h1 - l1))
    }

    @Test fun fittedEstimateMatchesPc() {
        val steady = parse(120, 120, 120, 120, 120, 120)
        assertTrue(steady.forecast!! > 118 && steady.forecast!! < 128 && steady.forecastLow!! < 105 && steady.forecastHigh!! > 135)
        assertTrue(parse(260, 260, 260, 260, 260, 260).forecast!! < 255)
        val flat80 = parse(80, 80, 81, 80, 79, 80)
        assertTrue(flat80.forecast!! > 78 && flat80.forecast!! < 95)
        // Exact values from the Windows build (src/Learned.cs), so both apps show the same numbers.
        for ((values, expected) in listOf(
            intArrayOf(130, 120, 110, 100, 90, 80) to doubleArrayOf(149.8555, 112.6555, 194.1555),
            intArrayOf(150, 147, 141, 138, 132, 128) to doubleArrayOf(157.1835, 137.5835, 183.0835))) {
            val r = Reading.parse(series(values, 5), now)!!
            assertEquals(expected[0], r.forecast!!, 1e-3); assertEquals(expected[1], r.forecastLow!!, 1e-3); assertEquals(expected[2], r.forecastHigh!!, 1e-3)
        }
        // At 96 (100 or below) the near-low rule shows the damped trend, as on the PC.
        val near = Reading.parse(series(intArrayOf(96, 101, 108, 112, 118, 121), 5), now)!!
        LearnedEstimate.current = null
        val nearDamped = Reading.parse(series(intArrayOf(96, 101, 108, 112, 118, 121), 5), now)!!
        assertEquals(nearDamped.forecast!!, near.forecast!!, 0.0); assertEquals(nearDamped.forecastLow!!, near.forecastLow!!, 0.0)
    }

    private fun trace(vararg values: Int) = values.mapIndexed { k, v -> Reading(v, now - 300_000L * k, null) }

    /** Mirrors HorizonChecks in src/Verification.cs. */
    @Test fun shortHorizons() {
        val flat = trace(120, 120, 120, 120, 120, 120); TrendModel.apply(flat, null)
        val r = flat[0]
        assertTrue(r.ahead!!.all { it != null && kotlin.math.abs(it - 120) < 2 })
        val w = DoubleArray(3) { r.aheadHigh!![it]!! - r.aheadLow!![it]!! }
        assertTrue(w[0] < w[1] && w[1] < w[2] && w[2] < r.forecastHigh!! - r.forecastLow!!)
        val fall = trace(150, 156, 162, 168, 174, 180); TrendModel.apply(fall, null)
        val a = fall[0].ahead!!
        assertTrue(a[0]!! < 150 && a[0]!! > a[1]!! && a[1]!! > a[2]!! && a[2]!! > fall[0].forecast!!)

        val near1 = trace(95, 95, 95, 95, 95, 95); val near2 = trace(95, 95, 95, 95, 95, 95)
        TrendModel.apply(near1, LearnedEstimate.REFERENCE); TrendModel.apply(near2, null)
        assertEquals(near2[0].forecast!!, near1[0].forecast!!, 0.0); assertEquals(near2[0].forecastLow!!, near1[0].forecastLow!!, 0.0)
        val c = trace(150, 150, 150, 150, 150, 150); val d = trace(150, 150, 150, 150, 150, 150)
        TrendModel.apply(c, LearnedEstimate.REFERENCE); TrendModel.apply(d, null)
        assertTrue(c[0].forecast != d[0].forecast && c[0].ahead!![0] == d[0].ahead!![0])

        val ref = LearnedEstimate.REFERENCE
        val five = HorizonFit(5, doubleArrayOf(10.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0), doubleArrayOf(-5.0, -5.0, -5.0, -5.0), doubleArrayOf(5.0, 5.0, 5.0, 5.0))
        val shortModel = FittedModel(ref.coefficients, ref.low10, ref.high90, short = listOf(five))
        val e = trace(150, 150, 150, 150, 150, 150); TrendModel.apply(e, shortModel)
        assertEquals(160.0, e[0].ahead!![0]!!, 0.01); assertTrue(e[0].aheadLow!![0]!! < 160)
        assertEquals(d[0].ahead!![1]!!, e[0].ahead!![1]!!, 0.01)
        assertNotNull(shortModel.shortFor(5)); assertNull(shortModel.shortFor(10))
        assertTrue(!HorizonFit(20, five.coefficients, five.low10, five.high90).isValid())

        val back = FittedModel.fromJson(shortModel.toJson())!!
        assertEquals(10.0, back.shortFor(5)!!.coefficients[0], 0.0)
        val old = FittedModel.fromJson(ref.toJson())!!
        assertTrue(old.short == null && old.shortFor(5) == null)

        val fit = ModelFitter.fit(synthetic(21)).model!!
        assertTrue(fit.short == null || fit.short!!.all { it.isValid() && it.minutes in Reading.SHORT_HORIZONS && it.fittedMiss < it.dampedMiss })
    }

    @Test fun horizonText() {
        val r = parse(130, 120, 110, 100, 90, 80)
        val (m, lo, hi) = r.estimateAt(10)!!
        assertEquals("est. ~${Math.round(m!!)} (${Math.round(lo!!)}–${Math.round(hi!!)}) in 10m", Format.estimate(r, false, 10))
        assertEquals(Format.estimate(r, false), Format.estimate(r, false, 20))
        assertTrue(Regex("^est\\. ~\\d+\\.\\d \\(\\d+\\.\\d–\\d+\\.\\d\\) in 5m$").matches(Format.estimate(r, true, 5)!!))
        assertNull(Format.estimate(r, false, 7))
        assertEquals(20, Store.validMinutes(0)); assertEquals(20, Store.validMinutes(7)); assertEquals(10, Store.validMinutes(10))
    }

    @Test fun thresholds() {
        val flat = parse(80, 80, 81, 80, 79, 80)
        assertNull(flat.lowInMinutes); assertNull(flat.highInMinutes)
        val slide = parse(95, 100, 105, 110, 115, 120)
        assertNull(slide.lowInMinutes); assertTrue(!slide.lowNow)
        val drop = parse(105, 120, 135, 150, 165, 180)
        assertTrue(drop.lowInMinutes!! in 5..30)
        assertTrue(Format.threshold(drop, false)!!.startsWith("Heading below 70 in ~"))
        val nearLow = parse(84, 88, 92, 96, 100, 104)
        assertTrue(nearLow.lowNow)
        assertEquals("Low possible now · check finger stick", Format.threshold(nearLow, false))
        val recovering = parse(68, 60, 55, 52)
        assertTrue(!recovering.lowNow && recovering.lowInMinutes == null)
        val climb = parse(235, 225, 215, 205, 195, 185)
        assertTrue(climb.highInMinutes!! in 3..15)
        assertNull(climb.lowInMinutes)
    }

    @Test fun gapsAndShortHistory() {
        assertNull(Reading.parse(series(intArrayOf(110, 100), 15), now)!!.delta)
        assertNull(Reading.parse(series(intArrayOf(110, 105), 5), now)!!.forecast)
        assertEquals(5.0, Reading.parse(series(intArrayOf(110, 100), 10), now)!!.delta!!, 1e-9)
    }

    @Test fun parsing() {
        assertNull(Reading.parse("[]", now))
        assertEquals(110, Reading.parse("[{\"sgv\":90,\"date\":${now - 60000}},{\"sgv\":110,\"date\":$now}]", now)!!.mgdl)
        assertEquals("FortyFiveUp", Reading.parse("[{\"sgv\":90,\"date\":$now,\"trend\":3}]", now)!!.direction)
        assertNotNull(Reading.parse("[{\"sgv\":90,\"dateString\":\"2027-01-15T08:00:00Z\"}]", now))
        try { Reading.parse("[{\"sgv\":100}]", now); throw AssertionError("missing timestamp accepted") } catch (e: IllegalArgumentException) { }
        try { Reading.parse("[{\"sgv\":100,\"dateString\":\"2099-01-01T00:00:00Z\"}]", now); throw AssertionError("future accepted") } catch (e: IllegalArgumentException) { }
    }

    @Test fun iobParsing() {
        assertEquals(1.35, Gluroo.parseIob("[{\"glurooIob\":1.35,\"glurooCob\":0}]")!!, 1e-9)
        assertEquals(0.0, Gluroo.parseIob("{\"glurooIob\":\"0\"}")!!, 1e-9)
        assertNull(Gluroo.parseIob("[{\"glurooCob\":0}]"))
        assertEquals(2.5, Gluroo.parseIob("[{\"loop\":{\"iob\":{\"iob\":2.5}}}]")!!, 1e-9)
        assertEquals(0.75, Gluroo.parseIob("[{\"openaps\":{\"iob\":[{\"iob\":0.75},{\"iob\":0.5}]}}]")!!, 1e-9)
        assertEquals(1.2, Gluroo.parseIob("[{\"openaps\":{\"iob\":{\"iob\":1.2}}}]")!!, 1e-9)
        assertNull(Gluroo.parseIob("[{\"uploader\":{\"battery\":50}}]"))
        try { Gluroo.parseIob("[{\"glurooIob\":500}]"); throw AssertionError("implausible accepted") } catch (e: IllegalArgumentException) { }
        assertEquals("0.00", Format.iob(-0.001))
    }

    @Test fun serverAndHeader() {
        assertEquals("https://abc-1.ns.gluroo.com", Gluroo.validateServer(" https://ABC-1.ns.gluroo.com/ "))
        assertEquals("https://my.nightscout.example:8443/cgm", Gluroo.validateServer("https://My.Nightscout.example:8443/cgm/"))
        assertEquals("https://ns.example.org", Gluroo.validateServer("https://ns.example.org:443"))
        assertTrue(Gluroo.isGluroo("https://abc.ns.gluroo.com") && !Gluroo.isGluroo("https://abc.ns.gluroo.com.evil.test") && !Gluroo.isGluroo("https://ns.example.org"))
        assertEquals("Nightscout", Gluroo.sourceName("https://ns.example.org"))
        for (bad in listOf("http://abc.ns.gluroo.com", "https://abc.ns.gluroo.com/api/v1", "https://abc.ns.gluroo.com?token=x", "https://ns.example.org/cgm/api",
                "https://user@ns.example.org", "https://ns.example.org/a%2Fb", "https://ns.example.org/#x", "not a url"))
            try { Gluroo.validateServer(bad); throw AssertionError("accepted $bad") } catch (e: IllegalArgumentException) { }
        // SHA-1 of "test", the same vector the PC tests use.
        assertEquals("a94a8fe5ccb19ba61c4c0873d391e987982fbbd3", Gluroo.header("test", false))
        val token = Gluroo.accessToken(" readable-0123456789abcdef ")
        assertEquals("token:readable-0123456789abcdef", token)
        assertTrue(Gluroo.isToken(token) && Gluroo.credential(token) == token && !Gluroo.isToken(Gluroo.header("test", false)))
        for (bad in listOf("has space", "https://ns.example.org/?token=x", "token:"))
            try { Gluroo.accessToken(bad); throw AssertionError("accepted token $bad") } catch (e: IllegalArgumentException) { }
    }

    @Test fun pollPolicyMatchesPc() {
        val p = PollPolicy()
        val t = now
        p.begin(t); p.success(t, t - 30_000)
        assertEquals(t - 30_000 + 315_000, p.next)
        p.begin(t); p.success(t, t - 300_000)
        assertEquals(t + 120_000, p.next)
        p.begin(t); p.success(t, null)
        assertEquals(t + 300_000, p.next)
        p.fail(500, t); assertEquals(t + 120_000, p.next)
        p.fail(500, t); assertEquals(t + 240_000, p.next)
        p.fail(401, t); assertTrue(p.unauthorized && !p.canPoll(t + 10_000_000))
    }

    /** Mirrors the Windows self-test's sensor-quality checks. */
    @Test fun sensorQuality() {
        assertEquals("ok", parse(130, 120, 110, 100, 90, 80).quality.kind.code)
        val step = parse(222, 218, 160, 160, 158, 157)
        assertEquals(SensorQuality.Kind.JUMP, step.quality.kind); assertEquals(58, step.quality.size)
        assertEquals("est. paused · sudden +58 step", Format.estimate(step, false))
        assertEquals("est. paused · sudden +3.2 step", Format.estimate(step, true, 10))
        val old = parse(200, 200, 200, 200, 200, 200, 200, 200, 150)
        assertFalse(old.quality.flagged); assertTrue(Format.estimate(old, false)!!.startsWith("est. ~"))
        assertEquals("est. paused · sudden −45 step", Format.estimate(parse(92, 90, 135, 138, 140, 142), false))
        val gapJson = { minutes: Int -> "[{\"sgv\":140,\"date\":$now},{\"sgv\":138,\"date\":${now - 300_000}},{\"sgv\":136,\"date\":${now - 600_000}},{\"sgv\":120,\"date\":${now - 600_000 - minutes * 60_000L}}]" }
        assertEquals("est. paused · readings resumed after 49m gap", Format.estimate(Reading.parse(gapJson(49), now)!!, false))
        assertFalse(Reading.parse(gapJson(15), now)!!.quality.flagged)
        assertEquals("est. paused · above sensor range", Format.estimate(parse(401, 398, 392, 385), false))
        assertEquals("ok", SensorQuality.assess(null).kind.code)
        val back = SensorQuality.Result.fromCode("jump", -45)
        assertEquals(SensorQuality.Kind.JUMP, back.kind); assertEquals(SensorQuality.Kind.NONE, SensorQuality.Result.fromCode("bogus", 0).kind)
    }
}
