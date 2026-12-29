using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace N8
{
    /// <summary>
    /// Offline, CGM-only evaluation of estimate models at 5, 10, 15 and 20 minutes: --evaluate entries.json [--output folder] [--log forecast-log.csv].
    /// Leakage rules: every input is a reading at or before the forecast time; anything learned (fitted coefficients, ranges) comes only from
    /// other weeks, with a buffer around the week being scored; every model is scored on the same forecast moments, and only where the overlay
    /// would have shown an estimate. No network.
    /// </summary>
    public static class Evaluation
    {
        public static readonly int[] Horizons = { 5, 10, 15, 20 };
        public const int Folds = 4;
        /// <summary>Training points whose 20-minute target lands within this many minutes of the scored week are left out.</summary>
        public const double BufferMinutes = 60;
        /// <summary>Nightscout's ar2 plugin: log(BG/140) as an AR(2) with these coefficients, one step per 5 minutes.</summary>
        public static readonly double[] Ar2 = { -0.723, 1.716 };
        public const double Ar2Reference = 140;
        const int QualityCount = SensorQuality.ReadingsNeeded;

        public static readonly string[] ModelNames =
        {
            "No change",
            "Damped trend, range as shown",
            "Damped trend, learned range",
            "AR2 (Nightscout), learned range",
            "Fitted, damped below 70 (1.4.0)",
            "Fitted, damped near lows (1.5.0)",
            "Fit in use now (20m only)",
        };
        const int NoChange = 0, DampedShown = 1, Damped = 2, Ar2Model = 3, Fitted = 4, Hybrid = 5, InUse = 6, ModelCount = 7;

        public sealed class Point
        {
            public DateTimeOffset T; public int G; public double V, Scale; public int Fold;
            public List<Reading> Window, Recent; public double[] X;
            public double?[] Target = new double?[Horizons.Length];
            public double[] DampedMid = new double[Horizons.Length], DampedSd = new double[Horizons.Length], Ar2Mid = new double[Horizons.Length];
            /// <summary>[model][horizon] predictions; NaN when the model gave none.</summary>
            public double[,] Mid = Nan(), Low = Nan(), High = Nan();
            static double[,] Nan() { var a = new double[ModelCount, Horizons.Length]; for (int m = 0; m < ModelCount; m++) for (int h = 0; h < Horizons.Length; h++) a[m, h] = double.NaN; return a; }
        }

        public static int Run(string[] args)
        {
            int i = Array.IndexOf(args, "--evaluate");
            string file = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            if (file == null || !File.Exists(file)) return 2;
            int o = Array.IndexOf(args, "--output");
            string folder = o >= 0 && o + 1 < args.Length ? args[o + 1] : Path.GetDirectoryName(Path.GetFullPath(file));
            string appRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "N8GlucoseOverlay");
            int l = Array.IndexOf(args, "--log");
            string log = l >= 0 && l + 1 < args.Length ? args[l + 1] : Path.Combine(appRoot, ForecastLog.FileName);
            var readings = Reading.ParseAll(File.ReadAllText(file), DateTimeOffset.UtcNow.AddMinutes(5));
            var report = Report(readings, FittedModelStore.Load(appRoot), File.Exists(log) ? File.ReadAllLines(log) : null);
            File.WriteAllText(Path.Combine(folder, "evaluation.txt"), report, new UTF8Encoding(false));
            return 0;
        }

        /// <summary>Forecast moments, oldest first: each reading where the overlay would show an estimate (contiguous window, not noisy) and AR2 has the reading before.</summary>
        public static List<Point> Points(List<Reading> readings)
        {
            var d = new List<Reading>();
            foreach (var r in readings.OrderBy(r => r.Time))
                if (d.Count == 0 || (r.Time - d[d.Count - 1].Time).TotalSeconds >= 30) d.Add(new Reading { Mgdl = r.Mgdl, Time = r.Time, Direction = r.Direction });
            var points = new List<Point>();
            if (d.Count < 2) return points;
            double span = (d[d.Count - 1].Time - d[0].Time).TotalDays;
            var damped = TrendModel.Default.Copy(); damped.Learned = false; damped.Model = null;
            for (int i = 0; i < d.Count; i++)
            {
                var w = new List<Reading>();
                for (int k = i; k >= 0 && w.Count < GlurooClient.HistoryCount; k--) w.Add(new Reading { Mgdl = d[k].Mgdl, Time = d[k].Time, Direction = d[k].Direction });
                var window = Reading.Window(w, 30.5);
                if (window == null) continue;
                var st = TrendModel.Filter(window, damped);
                if (st.Noisy) continue;
                double step = (window[0].Time - window[1].Time).TotalMinutes;
                if (step < 2.5 || step > 7.5) continue;
                var recent = new List<Reading>();
                for (int k = i; k >= 0 && recent.Count < QualityCount; k--) recent.Add(d[k]);
                var p = new Point { T = d[i].Time, G = d[i].Mgdl, V = st.Rate, Scale = st.Scale, Window = window, Recent = recent, X = LearnedEstimate.Features(window, st.Rate),
                    Fold = span <= 0 ? 0 : Math.Min(Folds - 1, (int)((d[i].Time - d[0].Time).TotalDays / (span / Folds))) };
                double y0 = Math.Log(window[1].Mgdl / Ar2Reference), y1 = Math.Log(window[0].Mgdl / Ar2Reference);
                for (int h = 0; h < Horizons.Length; h++)
                {
                    double mean, sd;
                    TrendModel.Project(st, Horizons[h], damped, out mean, out sd);
                    p.DampedMid[h] = mean; p.DampedSd[h] = sd;
                    var j = At(d, d[i].Time.AddMinutes(Horizons[h]), i + 1);
                    if (j != null) p.Target[h] = d[j.Value].Mgdl;
                }
                // AR2 steps of 5 minutes; horizons are multiples of 5.
                double a = y0, b = y1;
                for (int s = 1; s <= Horizons[Horizons.Length - 1] / 5; s++)
                {
                    double next = Ar2[0] * a + Ar2[1] * b; a = b; b = next;
                    int h = Array.IndexOf(Horizons, s * 5);
                    if (h >= 0) p.Ar2Mid[h] = Ar2Reference * Math.Exp(b);
                }
                points.Add(p);
            }
            return points;
        }

        /// <summary>Fills Mid/Low/High for every model, scoring each week with what was learned on the other weeks only.</summary>
        public static void Predict(List<Point> points, FittedModel inUse)
        {
            var shown = TrendModel.Default;
            foreach (var p in points)
                for (int h = 0; h < Horizons.Length; h++)
                {
                    p.Mid[NoChange, h] = p.G;
                    int s = Array.IndexOf(Reading.ShortHorizons, Horizons[h]);
                    double z = shown.RangeZ * (s >= 0 ? TrendModel.ShortRangeScale[s] : 1);
                    p.Mid[DampedShown, h] = p.DampedMid[h]; p.Low[DampedShown, h] = p.DampedMid[h] - z * p.DampedSd[h]; p.High[DampedShown, h] = p.DampedMid[h] + z * p.DampedSd[h];
                    p.Mid[Damped, h] = p.DampedMid[h]; p.Mid[Ar2Model, h] = p.Ar2Mid[h];
                }
            if (inUse != null && inUse.IsValid())
            {
                int h20 = Array.IndexOf(Horizons, 20);
                foreach (var p in points)
                {
                    double mid, low, high;
                    LearnedEstimate.Estimate(inUse, p.Window, p.V, p.Scale, out mid, out low, out high);
                    // As the overlay: near a low it shows the damped trend.
                    if (p.DampedMid[h20] < TrendModel.LowThreshold || Math.Min(p.G, p.DampedMid[h20]) <= TrendModel.NearLow) { mid = p.Mid[DampedShown, h20]; low = p.Low[DampedShown, h20]; high = p.High[DampedShown, h20]; }
                    p.Mid[InUse, h20] = mid; p.Low[InUse, h20] = low; p.High[InUse, h20] = high;
                }
            }
            for (int h = 0; h < Horizons.Length; h++)
                for (int k = 0; k < Folds; k++)
                {
                    var test = points.Where(p => p.Fold == k && p.Target[h] != null).ToList();
                    if (test.Count == 0) continue;
                    DateTimeOffset start = test[0].T, end = test[test.Count - 1].T;
                    var train = points.Where(p => p.Fold != k && p.Target[h] != null &&
                        (p.T.AddMinutes(Horizons[h] + BufferMinutes) < start || p.T > end.AddMinutes(BufferMinutes))).ToList();
                    if (train.Count < 200) continue;
                    var beta = ModelFitter.FitL1(train.Select(p => p.X).ToList(), train.Select(p => p.Target[h].Value - p.G).ToList());
                    foreach (var p in test) p.Mid[Fitted, h] = p.G + ModelFitter.Dot(beta, p.X);
                    // Ranges: 10th and 90th percentile of training misses, by speed, as the fitted estimate does.
                    int hh = h;
                    foreach (int m in new[] { NoChange, Damped, Ar2Model, Fitted })
                    {
                        int mm = m;
                        Func<Point, double> mid = m == Fitted ? (Func<Point, double>)(p => p.G + ModelFitter.Dot(beta, p.X)) : (p => p.Mid[mm, hh]);
                        var q = Quantiles(train, mid, h);
                        foreach (var p in test)
                        {
                            int b = LearnedEstimate.Speed(p.V);
                            p.Low[m, h] = p.Mid[m, h] + q[b, 0]; p.High[m, h] = p.Mid[m, h] + q[b, 1];
                        }
                    }
                    foreach (var p in test)
                    {
                        if (p.DampedMid[Array.IndexOf(Horizons, 20)] < TrendModel.LowThreshold)
                        { p.Mid[Fitted, h] = p.Mid[Damped, h]; p.Low[Fitted, h] = p.Low[Damped, h]; p.High[Fitted, h] = p.High[Damped, h]; }
                        // Candidate: the fitted estimate leans toward the middle, so near lows hand over to the damped trend earlier.
                        bool near = Math.Min(p.G, p.DampedMid[h]) <= TrendModel.NearLow;
                        int src = near ? Damped : Fitted;
                        p.Mid[Hybrid, h] = p.Mid[src, h]; p.Low[Hybrid, h] = p.Low[src, h]; p.High[Hybrid, h] = p.High[src, h];
                    }
                }
        }


        static double[,] Quantiles(List<Point> train, Func<Point, double> mid, int h)
        {
            var bySpeed = Enumerable.Range(0, 4).Select(_ => new List<double>()).ToArray();
            var all = new List<double>();
            foreach (var p in train)
            {
                double r = p.Target[h].Value - mid(p);
                if (double.IsNaN(r)) continue;
                bySpeed[LearnedEstimate.Speed(p.V)].Add(r); all.Add(r);
            }
            all.Sort();
            var q = new double[4, 2];
            for (int b = 0; b < 4; b++)
            {
                var l = bySpeed[b].Count >= 50 ? bySpeed[b] : all;
                l.Sort();
                if (l.Count == 0) continue;
                q[b, 0] = Math.Min(0, l[(int)(l.Count * 0.1)]); q[b, 1] = Math.Max(0, l[Math.Min(l.Count - 1, (int)(l.Count * 0.9))]);
            }
            return q;
        }

        public sealed class Score
        {
            public int N, InRange, Ranged, Fast, Rise, LowN, MissedLow;
            public double Abs, Sq, Bias, FastAbs, RiseAbs, LowAbs;
            public List<double> Errors = new List<double>(), Widths = new List<double>();
            public double[] FoldAbs = new double[Folds]; public int[] FoldN = new int[Folds];
            public double[] HourAbs = new double[6]; public int[] HourN = new int[6];
            public void Add(Point p, double mid, double low, double high, double actual)
            {
                double miss = mid - actual;
                N++; Abs += Math.Abs(miss); Sq += miss * miss; Bias += miss; Errors.Add(Math.Abs(miss));
                if (!double.IsNaN(low) && !double.IsNaN(high)) { Ranged++; Widths.Add(high - low); if (actual >= low && actual <= high) InRange++; }
                if (p.V <= -1) { Fast++; FastAbs += Math.Abs(miss); }
                if (p.V >= 1) { Rise++; RiseAbs += Math.Abs(miss); }
                if (actual <= 80) { LowN++; LowAbs += Math.Abs(miss); }
                if (actual <= TrendModel.LowThreshold && mid >= 90) MissedLow++;
                FoldAbs[p.Fold] += Math.Abs(miss); FoldN[p.Fold]++;
                int block = p.T.ToLocalTime().Hour / 4; HourAbs[block] += Math.Abs(miss); HourN[block]++;
            }
            public double Mae { get { return N > 0 ? Abs / N : double.NaN; } }
            public double Fold(int k) { return FoldN[k] > 0 ? FoldAbs[k] / FoldN[k] : double.NaN; }
        }

        /// <summary>[model, horizon] scores over the moments where every model with a value at that horizon had one.</summary>
        public static Score[,] Scores(List<Point> points)
        {
            var scores = new Score[ModelCount, Horizons.Length];
            for (int m = 0; m < ModelCount; m++) for (int h = 0; h < Horizons.Length; h++) scores[m, h] = new Score();
            for (int h = 0; h < Horizons.Length; h++)
            {
                var models = Enumerable.Range(0, ModelCount).Where(m => points.Any(p => !double.IsNaN(p.Mid[m, h]))).ToList();
                foreach (var p in points)
                {
                    if (p.Target[h] == null || models.Any(m => double.IsNaN(p.Mid[m, h]))) continue;
                    foreach (int m in models) scores[m, h].Add(p, p.Mid[m, h], p.Low[m, h], p.High[m, h], p.Target[h].Value);
                }
            }
            return scores;
        }

        static string F(double v, string format = "0.0") { return double.IsNaN(v) ? "-" : v.ToString(format, CultureInfo.InvariantCulture); }

        public static string Report(List<Reading> readings, FittedModel inUse, string[] logLines)
        {
            var b = new StringBuilder();
            var points = Points(readings);
            if (points.Count < 500) return "Not enough unbroken CGM history to evaluate (" + points.Count + " forecast moments).\r\n";
            Predict(points, inUse);
            var scores = Scores(points);
            DateTimeOffset first = readings.Min(r => r.Time), last = readings.Max(r => r.Time);
            b.AppendLine("N8 estimate evaluation (CGM only) · " + readings.Count + " readings, " + F((last - first).TotalDays) + " days, " + first.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " to " + last.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            b.AppendLine(points.Count + " forecast moments where the overlay would show an estimate. Truth is the CGM reading at each horizon (within 2.5 min).");
            b.AppendLine("Inputs: only readings at or before each moment; no insulin, carbs or activity.");
            b.AppendLine("Fitted coefficients and learned ranges come from the other blocks only (history split into " + Folds + " blocks of " + F((last - first).TotalDays / Folds) + " days), leaving out training moments within " + BufferMinutes + " min (plus the horizon) of the block scored.");
            b.AppendLine("Every model is scored on the same moments.");
            b.AppendLine("Assumes each reading was available when taken; see the arrival section for how late they really arrive.");
            if (inUse != null)
            {
                var t = inUse.Fitted;
                bool overlaps = t == null || t.Value > first;
                b.AppendLine("Fit in use: fitted " + (t == null ? "on an unknown date" : t.Value.ToString("yyyy-MM-dd")) + (overlaps ? "; may overlap this history, so its score can be optimistic." : ", before this history: a fair out-of-sample score."));
            }
            b.AppendLine();
            for (int h = 0; h < Horizons.Length; h++)
            {
                b.AppendLine("== " + Horizons[h] + " minutes ahead (" + scores[NoChange, h].N + " moments)");
                b.AppendLine("Model                               MAE   RMSE   bias  P95  in 80%  width  fall≥1  rise≥1  ≤80   lows missed");
                for (int m = 0; m < ModelCount; m++)
                {
                    var s = scores[m, h];
                    if (s.N == 0) continue;
                    s.Errors.Sort(); s.Widths.Sort();
                    b.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-34} {1,5} {2,6} {3,6} {4,4} {5,6} {6,6} {7,7} {8,7} {9,5} {10,4}",
                        ModelNames[m], F(s.Mae), F(Math.Sqrt(s.Sq / s.N)), F(s.Bias / s.N, "+0.0;-0.0"), F(s.Errors[(int)(s.N * 0.95)], "0"),
                        s.Ranged > 0 ? F(100.0 * s.InRange / s.Ranged, "0") + "%" : "-", s.Widths.Count > 0 ? F(s.Widths[s.Widths.Count / 2], "0") : "-",
                        F(s.Fast > 0 ? s.FastAbs / s.Fast : double.NaN), F(s.Rise > 0 ? s.RiseAbs / s.Rise : double.NaN), F(s.LowN > 0 ? s.LowAbs / s.LowN : double.NaN), s.MissedLow));
                }
                var f = scores[Hybrid, h]; var d = scores[Damped, h];
                int better = Enumerable.Range(0, Folds).Count(k => f.Fold(k) < d.Fold(k));
                b.AppendLine("By block, fitted near lows/damped MAE: " + string.Join("  ", Enumerable.Range(0, Folds).Select(k => F(f.Fold(k)) + "/" + F(d.Fold(k)))) + "   fitted better in " + better + " of " + Folds);
                b.AppendLine();
            }
            int h20 = Array.IndexOf(Horizons, 20);
            // The z that would make the damped range hold 80% here, for calibrating RangeZ per horizon.
            b.Append("Damped range z for 80% coverage on this history (shown: " + F(TrendModel.Default.RangeZ, "0.00") + "):");
            for (int h = 0; h < Horizons.Length; h++)
            {
                var z = points.Where(p => p.Target[h] != null && p.DampedSd[h] > 0).Select(p => Math.Abs(p.Target[h].Value - p.DampedMid[h]) / p.DampedSd[h]).OrderBy(v => v).ToList();
                if (z.Count > 0) b.Append("  " + Horizons[h] + "m " + F(z[(int)(z.Count * 0.8)], "0.00"));
            }
            b.AppendLine();
            b.AppendLine();
            b.AppendLine("== 20 minutes ahead by time of day (local), MAE: no change / damped / fitted near lows (1.5.0)");
            for (int k = 0; k < 6; k++)
                b.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:00}-{1:00}  {2,5} {3,5} {4,5}   ({5} moments)", k * 4, k * 4 + 4,
                    F(Hour(scores[NoChange, h20], k)), F(Hour(scores[Damped, h20], k)), F(Hour(scores[Hybrid, h20], k)), scores[Damped, h20].HourN[k]));
            b.AppendLine();
            b.AppendLine("MAE: average miss, mg/dL. bias > 0: estimate too high. P95: 95th-percentile miss. in 80%: how often the reading fell inside the range (aim 80%).");
            b.AppendLine("fall≥1 / rise≥1: MAE while the filtered rate was at least 1 mg/dL/min down / up. ≤80: MAE when the later reading was 80 or below.");
            b.AppendLine("lows missed: later reading 70 or below while the estimate said 90 or more.");
            b.AppendLine();
            b.Append(QualityReport(points));
            b.AppendLine();
            string arrival = ForecastLog.ArrivalReport(logLines);
            b.Append(arrival.Length > 0 ? arrival : "Reading arrival: no arrival times in the forecast log yet (recorded from 1.5.0 on).\r\n");
            return b.ToString();
        }

        static double Hour(Score s, int k) { return s.HourN[k] > 0 ? s.HourAbs[k] / s.HourN[k] : double.NaN; }

        /// <summary>How the estimate did at moments a sensor-quality flag would pause it, against the rest: the shown settings and a few neighbours.</summary>
        public static string QualityReport(List<Point> points)
        {
            var b = new StringBuilder();
            int h20 = Array.IndexOf(Horizons, 20);
            var scored = points.Where(p => p.Target[h20] != null && p.Recent != null).ToList();
            b.AppendLine("== Sensor-quality flags, 20 minutes ahead (" + scored.Count + " moments; the estimate is paused while flagged)");
            b.AppendLine("Setting                     flagged   MAE flagged/other (damped)   (fitted near lows)   miss>40 flagged/other   above  below  step  gap");
            var d = SensorQuality.Default;
            var variants = new List<KeyValuePair<string, SensorQuality.Options>>
            {
                new KeyValuePair<string, SensorQuality.Options>("shown: step " + d.JumpMgdl + ", gap " + d.GapMinutes, d),
            };
            foreach (int j in new[] { 30, 50, 60 }) { var o = d.Copy(); o.JumpMgdl = j; variants.Add(new KeyValuePair<string, SensorQuality.Options>("step " + j, o)); }
            foreach (int g in new[] { 15, 40 }) { var o = d.Copy(); o.GapMinutes = g; variants.Add(new KeyValuePair<string, SensorQuality.Options>("gap " + g, o)); }
            foreach (var v in variants)
            {
                int n = 0, bigF = 0, bigO = 0; double dF = 0, dO = 0, hF = 0, hO = 0; int hFn = 0, hOn = 0;
                var kinds = new int[5];
                foreach (var p in scored)
                {
                    var q = SensorQuality.Assess(p.Recent, v.Value);
                    double actual = p.Target[h20].Value, miss = Math.Abs(p.Mid[DampedShown, h20] - actual);
                    double hm = p.Mid[Hybrid, h20];
                    if (q.Flagged)
                    {
                        n++; kinds[(int)q.Kind]++; dF += miss; if (miss > 40) bigF++;
                        if (!double.IsNaN(hm)) { hF += Math.Abs(hm - actual); hFn++; }
                    }
                    else
                    {
                        dO += miss; if (miss > 40) bigO++;
                        if (!double.IsNaN(hm)) { hO += Math.Abs(hm - actual); hOn++; }
                    }
                }
                int other = scored.Count - n;
                b.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-27} {1,5} {2,5}%   {3,6} / {4,-6}               {5,6} / {6,-6}      {7,6} / {8,-6}      {9,5} {10,6} {11,5} {12,4}",
                    v.Key, n, F(100.0 * n / Math.Max(1, scored.Count), "0.0"), F(n > 0 ? dF / n : double.NaN), F(other > 0 ? dO / other : double.NaN),
                    F(hFn > 0 ? hF / hFn : double.NaN), F(hOn > 0 ? hO / hOn : double.NaN),
                    F(n > 0 ? 100.0 * bigF / n : double.NaN, "0") + "%", F(other > 0 ? 100.0 * bigO / other : double.NaN, "0") + "%",
                    kinds[(int)SensorQuality.Kind.AboveRange], kinds[(int)SensorQuality.Kind.BelowRange], kinds[(int)SensorQuality.Kind.Jump], kinds[(int)SensorQuality.Kind.Resumed]));
            }
            b.AppendLine("A flag earns its place when flagged moments miss by clearly more than the others (the estimate would have misled).");
            return b.ToString();
        }

        static int? At(List<Reading> d, DateTimeOffset target, int from)
        {
            int best = -1;
            for (int k = from; k < d.Count && d[k].Time <= target.AddMinutes(2.5); k++)
                if (d[k].Time >= target.AddMinutes(-2.5) && (best < 0 || Math.Abs((d[k].Time - target).TotalSeconds) < Math.Abs((d[best].Time - target).TotalSeconds))) best = k;
            return best < 0 ? (int?)null : best;
        }
    }
}
