using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace N8
{
    /// <summary>
    /// A 20-minute estimate fitted to one person's own CGM history: the change in 20 minutes as a weighted sum of
    /// LearnedEstimate.FeatureNames, plus a range from the 10th and 90th percentile misses at four speeds.
    /// </summary>
    public sealed class FittedModel
    {
        public double[] Coefficients { get; set; }
        /// <summary>10th and 90th percentile misses by speed: under 0.5, 0.5-1, 1-2, 2+ mg/dL/min.</summary>
        public double[] Low10 { get; set; }
        public double[] High90 { get; set; }
        /// <summary>When it was fitted (UTC, ISO 8601), the days and estimates it was fitted on.</summary>
        public string FittedUtc { get; set; }
        public double Days { get; set; }
        public int Samples { get; set; }
        /// <summary>Average 20-minute miss on weeks it was not fitted on, and the same for the damped trend and "no change".</summary>
        public double FittedMiss { get; set; }
        public double DampedMiss { get; set; }
        public double NoChangeMiss { get; set; }
        public int WeeksBetter { get; set; }
        public int InRangePercent { get; set; }
        /// <summary>Optional 5/10/15-minute fits (from 1.5.0), each kept only if it beat the damped trend at its horizon. Fits saved by
        /// older versions have none and show the damped trend at those horizons.</summary>
        public HorizonFit[] Short { get; set; }

        /// <summary>The valid fit for this many minutes ahead, or null.</summary>
        public HorizonFit ShortFor(int minutes)
        {
            if (Short == null) return null;
            foreach (var s in Short) if (s != null && s.Minutes == minutes && s.IsValid()) return s;
            return null;
        }

        [ScriptIgnore]
        public DateTimeOffset? Fitted
        {
            get
            {
                DateTimeOffset t;
                return DateTimeOffset.TryParse(FittedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t) ? t : (DateTimeOffset?)null;
            }
        }

        /// <summary>Shape and plausibility only; whether it beats the damped trend is decided when it is fitted.</summary>
        public bool IsValid()
        {
            if (Coefficients == null || Coefficients.Length != LearnedEstimate.FeatureCount || Low10 == null || Low10.Length != 4 || High90 == null || High90.Length != 4) return false;
            if (Coefficients.Any(c => double.IsNaN(c) || double.IsInfinity(c) || Math.Abs(c) > 1000)) return false;
            for (int b = 0; b < 4; b++)
                if (double.IsNaN(Low10[b]) || double.IsNaN(High90[b]) || Low10[b] > 0 || High90[b] < 0 || High90[b] - Low10[b] > 250) return false;
            return true;
        }
    }

    /// <summary>A fit for a shorter horizon: same features and range shape as the 20-minute fit.</summary>
    public sealed class HorizonFit
    {
        public int Minutes { get; set; }
        public double[] Coefficients { get; set; }
        public double[] Low10 { get; set; }
        public double[] High90 { get; set; }
        /// <summary>Average miss on weeks it was not fitted on, and the damped trend's at the same horizon.</summary>
        public double FittedMiss { get; set; }
        public double DampedMiss { get; set; }
        public bool IsValid()
        {
            if (Minutes <= 0 || Minutes >= Reading.ForecastMinutes) return false;
            return new FittedModel { Coefficients = Coefficients, Low10 = Low10, High90 = High90 }.IsValid();
        }
    }

    /// <summary>
    /// The shown 20-minute estimate when a fitted model is in use (Options.Learned with LearnedEstimate.Current set).
    /// Low and high notices always stay with the damped trend. There is deliberately no term for "lows bounce back":
    /// that bounce is someone treating the low, and an estimate that assumes treatment would talk itself out of warning.
    /// Keep the features identical to android/.../Trend.kt.
    /// </summary>
    public static class LearnedEstimate
    {
        public const int FeatureCount = 8;
        public static readonly string[] FeatureNames = { "intercept", "rate", "rate×|rate|/2", "bend×10", "last step", "(level−120)/100", "above 200/100", "rate×(level−120)/100" };

        /// <summary>The fitted model in use, or null to show the damped trend. Set from the saved fit at startup.</summary>
        public static FittedModel Current;

        /// <summary>
        /// The developer's first fit (30 days, 10-27 to 11-26-2026): average miss 16.6 mg/dL on weeks it was not fitted on,
        /// against 18.4 for the damped trend. Kept for the self-test and as an example; never used for anyone by default.
        /// </summary>
        public static readonly FittedModel Reference = new FittedModel
        {
            Coefficients = new[] { 3.2571, 7.7801, -1.8074, -1.6791, 2.9796, -12.6265, 10.8305, -0.2176 },
            Low10 = new[] { -18.6, -19.6, -22.8, -37.2 }, High90 = new[] { 21.6, 25.9, 35.2, 44.3 },
            FittedUtc = "2026-11-26T22:00:00Z", Days = 30, Samples = 8443, FittedMiss = 16.6, DampedMiss = 18.4, NoChangeMiss = 18.8, WeeksBetter = 4, InRangePercent = 79,
        };

        /// <summary>window: newest first, contiguous (gaps up to 7.5 min), within 30 minutes; rate: Kalman mg/dL/min.</summary>
        public static double[] Features(List<Reading> window, double rate)
        {
            var newest = window[0];
            double g = newest.Mgdl, lastStep = rate;
            if (window.Count > 1) lastStep = (newest.Mgdl - window[1].Mgdl) / Math.Max(1, (newest.Time - window[1].Time).TotalMinutes);
            return new[] { 1, rate, rate * Math.Abs(rate) / 2, Bend(window) * 10, lastStep, (g - 120) / 100, Math.Max(0, g - 200) / 100, rate * (g - 120) / 100 };
        }

        public static int Speed(double rate) { double a = Math.Abs(rate); return a < 0.5 ? 0 : a < 1 ? 1 : a < 2 ? 2 : 3; }

        /// <summary>roughness: the filter's variance factor (1 = readings as smooth as expected); it widens the range as the damped trend's does.</summary>
        public static void Estimate(FittedModel model, List<Reading> window, double rate, double roughness, out double mid, out double low, out double high)
        {
            Estimate(model.Coefficients, model.Low10, model.High90, window, rate, roughness, out mid, out low, out high);
        }
        public static void Estimate(HorizonFit fit, List<Reading> window, double rate, double roughness, out double mid, out double low, out double high)
        {
            Estimate(fit.Coefficients, fit.Low10, fit.High90, window, rate, roughness, out mid, out low, out high);
        }
        static void Estimate(double[] coefficients, double[] low10, double[] high90, List<Reading> window, double rate, double roughness, out double mid, out double low, out double high)
        {
            var x = Features(window, rate);
            double change = 0;
            for (int i = 0; i < FeatureCount; i++) change += coefficients[i] * x[i];
            mid = window[0].Mgdl + change;
            int b = Speed(rate);
            double widen = Math.Sqrt(Math.Max(1, roughness));
            low = mid + low10[b] * widen; high = mid + high90[b] * widen;
        }

        /// <summary>Second derivative (mg/dL/min²) of a least-squares quadratic; 0 with under 4 readings or under 15 minutes.</summary>
        public static double Bend(List<Reading> window)
        {
            var newest = window[0];
            int n = Math.Min(window.Count, 6);
            if (n < 4 || (newest.Time - window[n - 1].Time).TotalMinutes < 14.5) return 0;
            var a = new double[3, 4];
            for (int m = 0; m < n; m++)
            {
                double x = (window[m].Time - newest.Time).TotalMinutes;
                double[] p = { 1, x, x * x };
                for (int r = 0; r < 3; r++) { a[r, 3] += p[r] * window[m].Mgdl; for (int c = 0; c < 3; c++) a[r, c] += p[r] * p[c]; }
            }
            for (int c = 0; c < 3; c++)
            {
                int piv = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
                if (Math.Abs(a[piv, c]) < 1e-12) return 0;
                for (int k = 0; k < 4; k++) { double t = a[c, k]; a[c, k] = a[piv, k]; a[piv, k] = t; }
                for (int r = c + 1; r < 3; r++) { double f = a[r, c] / a[c, c]; for (int k = c; k < 4; k++) a[r, k] -= f * a[c, k]; }
            }
            return 2 * a[2, 3] / a[2, 2];
        }
    }

    /// <summary>
    /// "Fit to my data": fits the 20-minute estimate to downloaded CGM history by least absolute deviations, and checks it
    /// honestly first: four blocks of about a week, each scored by a model fitted on the other three. The result is only
    /// offered when it beats the damped trend overall and in at least three of the four blocks. Runs offline; keep in step
    /// with ModelFitter in android/.../Fit.kt.
    /// </summary>
    public static class ModelFitter
    {
        public const int Folds = 4, MinSamples = 2000;
        public const double MinDays = 14, MinGain = 0.2;

        public sealed class Result
        {
            public FittedModel Model;
            /// <summary>True when the model may be used; otherwise Reason says why not.</summary>
            public bool Usable;
            public string Reason;
            public double Days; public int Samples, Lows;
            public double[] FoldFitted = new double[Folds], FoldDamped = new double[Folds];
            /// <summary>Average miss of the fit already in use on the same estimates; null when none was passed or it is invalid.</summary>
            public double? CurrentMiss;
        }

        public enum AutoAction { Keep, Use, Revert }

        /// <summary>
        /// The automatic refit. Use the new fit only when it passed every check and is no worse than the fit in use on
        /// the same readings; go back to the damped trend when the fit in use no longer beats it; otherwise change nothing.
        /// </summary>
        public static AutoAction Decide(Result r, FittedModel current)
        {
            if (r == null || r.Model == null) return AutoAction.Keep;
            bool hasCurrent = current != null && r.CurrentMiss != null;
            // A fit from before 1.5.0 has no 5/10/15-minute fits; a new one that adds them may be up to MinGain worse at 20 minutes.
            double allowance = hasCurrent && current.Short == null && r.Model.Short != null ? MinGain : 0;
            if (r.Usable && (!hasCurrent || r.Model.FittedMiss <= r.CurrentMiss.Value + allowance)) return AutoAction.Use;
            if (hasCurrent && r.CurrentMiss.Value > r.Model.DampedMiss) return AutoAction.Revert;
            return AutoAction.Keep;
        }

        /// <summary>
        /// Flexible schedule. With a fit in use: due when the newer of the fit date and the last check is RefitDays old, so the fit
        /// follows a growing child or a new sensor type within a week. Without one: due daily, so the first fit lands as soon as
        /// LocalHistory reaches MinDays. Decide still only switches to a fit that scores better, so checking often is safe.
        /// </summary>
        public const int RefitDays = 7;
        public static bool RefitDue(DateTimeOffset now, DateTimeOffset? fitted, DateTimeOffset? lastCheck)
        {
            if (fitted == null) return lastCheck == null || now - lastCheck.Value >= TimeSpan.FromDays(1);
            DateTimeOffset last = fitted.Value;
            if (lastCheck != null && lastCheck > last) last = lastCheck.Value;
            return now - last >= TimeSpan.FromDays(RefitDays);
        }

        sealed class Sample { public DateTimeOffset T; public int G; public double V; public double[] X; public double Damped; public double Target; public int Fold; public double?[] ShortTarget; public double[] ShortDamped; }

        /// <summary>readings: any order; duplicates within 30 seconds are dropped.</summary>
        public static Result Fit(List<Reading> readings, FittedModel current = null)
        {
            var d = new List<Reading>();
            foreach (var r in readings.OrderBy(r => r.Time))
                if (d.Count == 0 || (r.Time - d[d.Count - 1].Time).TotalSeconds >= 30) d.Add(new Reading { Mgdl = r.Mgdl, Time = r.Time, Direction = r.Direction });
            var result = new Result();
            if (d.Count < 2) { result.Reason = "No CGM history came back."; return result; }
            double span = (d[d.Count - 1].Time - d[0].Time).TotalDays;
            result.Days = span;
            var damped = TrendModel.Default.Copy(); damped.Learned = false; damped.Model = null;
            var samples = new List<Sample>();
            for (int i = 0; i < d.Count; i++)
            {
                var w = new List<Reading>();
                for (int k = i; k >= 0 && w.Count < 6; k--) w.Add(new Reading { Mgdl = d[k].Mgdl, Time = d[k].Time, Direction = d[k].Direction });
                var window = Reading.Window(w, 30.5);
                if (window == null) continue;
                TrendModel.Apply(window, damped);
                var newest = window[0];
                if (newest.Forecast == null || newest.Rate == null) continue;
                int? j = At(d, d[i].Time.AddMinutes(Reading.ForecastMinutes), i + 1);
                if (j == null) continue;
                var shortTarget = new double?[Reading.ShortHorizons.Length]; var shortDamped = new double[Reading.ShortHorizons.Length];
                for (int h = 0; h < shortTarget.Length; h++)
                {
                    int? js = At(d, d[i].Time.AddMinutes(Reading.ShortHorizons[h]), i + 1);
                    if (js != null) shortTarget[h] = d[js.Value].Mgdl;
                    shortDamped[h] = newest.Ahead != null && newest.Ahead[h] != null ? newest.Ahead[h].Value : newest.Mgdl;
                }
                samples.Add(new Sample { T = d[i].Time, G = d[i].Mgdl, V = newest.Rate.Value, X = LearnedEstimate.Features(window, newest.Rate.Value), Damped = newest.Forecast.Value,
                    Target = d[j.Value].Mgdl, Fold = span <= 0 ? 0 : Math.Min(Folds - 1, (int)((d[i].Time - d[0].Time).TotalDays / (span / Folds))),
                    ShortTarget = shortTarget, ShortDamped = shortDamped });
            }
            result.Samples = samples.Count;
            for (int i = 1; i < d.Count; i++) if (d[i].Mgdl <= TrendModel.LowThreshold && d[i - 1].Mgdl > TrendModel.LowThreshold) result.Lows++;
            if (span < MinDays || samples.Count < MinSamples)
            {
                result.Reason = "Not enough history: " + span.ToString("0.0", CultureInfo.InvariantCulture) + " days and " + samples.Count + " usable estimates. A fit needs at least " + MinDays + " days of mostly unbroken CGM readings and " + MinSamples + " estimates.";
                return result;
            }

            // Out-of-fold scores.
            double fitted = 0, dampedSum = 0, none = 0; int count = 0, inRange = 0;
            var foldCount = new int[Folds];
            for (int k = 0; k < Folds; k++)
            {
                var train = samples.Where(s => s.Fold != k).ToList();
                if (train.Count < 100) continue;
                var model = Train(train);
                foreach (var s in samples.Where(s => s.Fold == k))
                {
                    double mid = s.G + Dot(model.Coefficients, s.X);
                    int b = LearnedEstimate.Speed(s.V);
                    double miss = Math.Abs(mid - s.Target), dmiss = Math.Abs(s.Damped - s.Target);
                    fitted += miss; dampedSum += dmiss; none += Math.Abs(s.G - s.Target); count++;
                    if (s.Target >= mid + model.Low10[b] && s.Target <= mid + model.High90[b]) inRange++;
                    result.FoldFitted[k] += miss; result.FoldDamped[k] += dmiss; foldCount[k]++;
                }
            }
            int better = 0;
            for (int k = 0; k < Folds; k++)
                if (foldCount[k] > 0) { result.FoldFitted[k] /= foldCount[k]; result.FoldDamped[k] /= foldCount[k]; if (result.FoldFitted[k] < result.FoldDamped[k]) better++; }

            if (current != null && current.IsValid() && samples.Count > 0)
                result.CurrentMiss = Math.Round(samples.Average(s => Math.Abs(s.G + Dot(current.Coefficients, s.X) - s.Target)), 2);

            var final = Train(samples);
            final.FittedUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            final.Days = Math.Round(span, 1); final.Samples = samples.Count; final.WeeksBetter = better;
            final.FittedMiss = Math.Round(fitted / Math.Max(1, count), 2); final.DampedMiss = Math.Round(dampedSum / Math.Max(1, count), 2);
            final.NoChangeMiss = Math.Round(none / Math.Max(1, count), 2); final.InRangePercent = 100 * inRange / Math.Max(1, count);
            result.Model = final;
            final.Short = ShortFits(samples);

            string probe = Probe(final);
            if (!final.IsValid()) result.Reason = "The fit came out implausible (extreme or missing numbers).";
            else if (probe != null) result.Reason = probe;
            else if (final.FittedMiss > final.DampedMiss - MinGain) result.Reason = "It did not beat the damped trend by enough (" + F(final.FittedMiss) + " vs " + F(final.DampedMiss) + " mg/dL average miss).";
            else if (better < Folds - 1) result.Reason = "It beat the damped trend in only " + better + " of " + Folds + " weeks; not consistent enough.";
            else result.Usable = true;
            return result;
        }

        /// <summary>Sanity checks on made-up traces: steady stays near steady, a fall projects lower, a rise higher.</summary>
        static string Probe(FittedModel m)
        {
            Func<int[], double> mid = values =>
            {
                var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
                var w = values.Select((v, k) => new Reading { Mgdl = v, Time = t0.AddMinutes(-5 * k) }).ToList();
                var o = TrendModel.Default.Copy(); o.Learned = false; o.Model = null;
                TrendModel.Apply(w, o);
                double a, lo, hi;
                LearnedEstimate.Estimate(m, w, w[0].Rate ?? 0, 1, out a, out lo, out hi);
                return a;
            };
            if (Math.Abs(mid(new[] { 120, 120, 120, 120, 120, 120 }) - 120) > 20) return "It moved a steady 120 by more than 20 mg/dL in 20 minutes.";
            if (mid(new[] { 150, 160, 170, 180, 190, 200 }) >= 150) return "It did not project a steady fall lower.";
            if (mid(new[] { 150, 140, 130, 120, 110, 100 }) <= 150) return "It did not project a steady rise higher.";
            return null;
        }

        /// <summary>
        /// 5/10/15-minute fits, each scored like the 20-minute one (out of fold, against the damped trend at that horizon) and kept
        /// only when it is better overall and in at least Folds - 1 blocks.
        /// </summary>
        static HorizonFit[] ShortFits(List<Sample> samples)
        {
            var kept = new List<HorizonFit>();
            for (int h = 0; h < Reading.ShortHorizons.Length; h++)
            {
                int hh = h;
                var usable = samples.Where(s => s.ShortTarget != null && s.ShortTarget[hh] != null).ToList();
                if (usable.Count < MinSamples) continue;
                Func<Sample, double> target = s => s.ShortTarget[hh].Value;
                double fitted = 0, damped = 0; int count = 0, better = 0;
                for (int k = 0; k < Folds; k++)
                {
                    var train = usable.Where(s => s.Fold != k).ToList();
                    var test = usable.Where(s => s.Fold == k).ToList();
                    if (train.Count < 100 || test.Count == 0) continue;
                    var model = Train(train, target);
                    double f = 0, d = 0;
                    foreach (var s in test) { f += Math.Abs(s.G + Dot(model.Coefficients, s.X) - target(s)); d += Math.Abs(s.ShortDamped[hh] - target(s)); }
                    fitted += f; damped += d; count += test.Count;
                    if (f < d) better++;
                }
                if (count == 0 || fitted >= damped || better < Folds - 1) continue;
                var final = Train(usable, target);
                var fit = new HorizonFit { Minutes = Reading.ShortHorizons[h], Coefficients = final.Coefficients, Low10 = final.Low10, High90 = final.High90,
                    FittedMiss = Math.Round(fitted / count, 2), DampedMiss = Math.Round(damped / count, 2) };
                if (fit.IsValid()) kept.Add(fit);
            }
            return kept.Count > 0 ? kept.ToArray() : null;
        }

        static FittedModel Train(List<Sample> samples) { return Train(samples, s => s.Target); }
        static FittedModel Train(List<Sample> samples, Func<Sample, double> target)
        {
            var beta = FitL1(samples.Select(s => s.X).ToList(), samples.Select(s => target(s) - s.G).ToList());
            var res = Enumerable.Range(0, 4).Select(_ => new List<double>()).ToArray();
            var all = new List<double>();
            foreach (var s in samples) { double r = target(s) - s.G - Dot(beta, s.X); res[LearnedEstimate.Speed(s.V)].Add(r); all.Add(r); }
            all.Sort();
            var low = new double[4]; var high = new double[4];
            for (int b = 0; b < 4; b++)
            {
                // Too few fast moves to trust their own spread: use everyone's, which is narrower than it should be, but only slightly.
                var l = res[b].Count >= 50 ? res[b] : all;
                l.Sort();
                low[b] = Math.Min(0, Math.Round(l[(int)(l.Count * 0.1)], 1)); high[b] = Math.Max(0, Math.Round(l[(int)(l.Count * 0.9)], 1));
            }
            return new FittedModel { Coefficients = beta.Select(c => Math.Round(c, 4)).ToArray(), Low10 = low, High90 = high };
        }

        static int? At(List<Reading> d, DateTimeOffset target, int from)
        {
            int best = -1;
            for (int k = from; k < d.Count && d[k].Time <= target.AddMinutes(2.5); k++)
                if (d[k].Time >= target.AddMinutes(-2.5) && (best < 0 || Math.Abs((d[k].Time - target).TotalSeconds) < Math.Abs((d[best].Time - target).TotalSeconds))) best = k;
            return best < 0 ? (int?)null : best;
        }

        internal static double Dot(double[] a, double[] b) { double t = 0; for (int i = 0; i < a.Length; i++) t += a[i] * b[i]; return t; }

        /// <summary>Least absolute deviations by reweighted least squares: fits the average miss directly and shrugs off sensor glitches.</summary>
        internal static double[] FitL1(List<double[]> xs, List<double> ys)
        {
            int p = xs[0].Length; var w = Enumerable.Repeat(1.0, ys.Count).ToArray(); var beta = new double[p];
            for (int it = 0; it < 40; it++)
            {
                var a = new double[p, p]; var b = new double[p];
                for (int m = 0; m < ys.Count; m++)
                    for (int r = 0; r < p; r++) { b[r] += w[m] * xs[m][r] * ys[m]; for (int c = 0; c < p; c++) a[r, c] += w[m] * xs[m][r] * xs[m][c]; }
                for (int r = 0; r < p; r++) a[r, r] += 1e-6 * (a[r, r] + 1);
                var next = Solve(a, b, p);
                if (next == null) break;
                beta = next;
                for (int m = 0; m < ys.Count; m++) w[m] = 1 / Math.Max(Math.Abs(ys[m] - Dot(beta, xs[m])), 1.0);
            }
            return beta;
        }

        static double[] Solve(double[,] a, double[] b, int p)
        {
            for (int c = 0; c < p; c++)
            {
                int piv = c;
                for (int r = c + 1; r < p; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
                if (Math.Abs(a[piv, c]) < 1e-12) return null;
                for (int k = 0; k < p; k++) { double t = a[c, k]; a[c, k] = a[piv, k]; a[piv, k] = t; }
                { double t = b[c]; b[c] = b[piv]; b[piv] = t; }
                for (int r = c + 1; r < p; r++)
                {
                    double f = a[r, c] / a[c, c];
                    for (int k = c; k < p; k++) a[r, k] -= f * a[c, k];
                    b[r] -= f * b[c];
                }
            }
            var x = new double[p];
            for (int r = p - 1; r >= 0; r--) { double t = b[r]; for (int k = r + 1; k < p; k++) t -= a[r, k] * x[k]; x[r] = t / a[r, r]; }
            return x;
        }

        static string F(double v) { return v.ToString("0.0", CultureInfo.InvariantCulture); }

        /// <summary>Plain-language summary for the confirmation dialog.</summary>
        public static string Report(Result r, bool mmol)
        {
            Func<double, string> u = v => mmol ? (v / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) + " mmol/L" : v.ToString("0.0", CultureInfo.InvariantCulture) + " mg/dL";
            var b = new StringBuilder();
            b.AppendLine("History: " + r.Days.ToString("0.0", CultureInfo.InvariantCulture) + " days, " + r.Samples + " estimates checked against the reading 20 minutes later.");
            if (r.Model != null)
            {
                var m = r.Model;
                b.AppendLine();
                b.AppendLine("Average miss on weeks each version was not fitted on:");
                b.AppendLine("  Fitted to this history:   " + u(m.FittedMiss));
                b.AppendLine("  Damped trend (built in):  " + u(m.DampedMiss));
                b.AppendLine("  Assume no change:         " + u(m.NoChangeMiss));
                if (r.CurrentMiss != null) b.AppendLine("  Fit in use now:           " + u(r.CurrentMiss.Value));
                b.AppendLine("Better than the damped trend in " + m.WeeksBetter + " of " + Folds + " weeks. The range held the later reading " + m.InRangePercent + "% of the time (aim: about 80%).");
                if (m.Short != null && m.Short.Length > 0)
                    b.AppendLine("Shorter estimates also fitted (they beat the damped trend at their horizon): " + string.Join(", ", m.Short.Select(s => s.Minutes + " min")) + ".");
            }
            b.AppendLine();
            b.AppendLine(r.Usable ? "This fit passed every check." : "Not offered: " + r.Reason);
            b.AppendLine("Low and high notices are unchanged; they always use the damped trend.");
            return b.ToString();
        }
    }

    /// <summary>The saved fit, as plain JSON beside settings.json (numbers only, no readings).</summary>
    public static class FittedModelStore
    {
        public const string FileName = "fitted-model.json";
        public static FittedModel Load(string root)
        {
            try
            {
                string path = Path.Combine(root, FileName);
                if (!File.Exists(path)) return null;
                var m = new JavaScriptSerializer().Deserialize<FittedModel>(File.ReadAllText(path));
                return m != null && m.IsValid() ? m : null;
            }
            catch (Exception) { return null; }
        }
        public static void Save(string root, FittedModel m)
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, FileName), temporary = path + ".tmp";
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(m), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        public static void Delete(string root)
        {
            string path = Path.Combine(root, FileName);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>One line per automatic refit check, beside settings.json: numbers and the decision only, no readings.</summary>
    public static class AutoRefitLog
    {
        public const string FileName = "auto-refit.log";
        public static void Append(string root, DateTimeOffset now, ModelFitter.AutoAction action, ModelFitter.Result r)
        {
            Func<double?, string> f = v => v == null ? "-" : v.Value.ToString("0.00", CultureInfo.InvariantCulture);
            var m = r == null ? null : r.Model;
            string line = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\t" + action +
                "\tdays=" + (r == null ? "-" : r.Days.ToString("0.0", CultureInfo.InvariantCulture)) + "\tsamples=" + (r == null ? 0 : r.Samples) +
                "\tnew=" + f(m == null ? (double?)null : m.FittedMiss) + "\tcurrent=" + f(r == null ? null : r.CurrentMiss) +
                "\tdamped=" + f(m == null ? (double?)null : m.DampedMiss) + "\tweeks=" + (m == null ? 0 : m.WeeksBetter) +
                "\tinrange=" + (m == null ? 0 : m.InRangePercent) + "\t" + (r == null || r.Usable ? "" : r.Reason) + Environment.NewLine;
            Directory.CreateDirectory(root);
            File.AppendAllText(Path.Combine(root, FileName), line, new UTF8Encoding(false));
        }
        /// <summary>Time of the last completed check, from the log's last line; null if none.</summary>
        public static DateTimeOffset? LastCheck(string root)
        {
            try
            {
                string path = Path.Combine(root, FileName);
                if (!File.Exists(path)) return null;
                var last = File.ReadAllLines(path).LastOrDefault(l => l.Length > 0);
                DateTimeOffset t;
                return last != null && DateTimeOffset.TryParse(last.Split('\t')[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t) ? t : (DateTimeOffset?)null;
            }
            catch (Exception) { return null; }
        }
    }
}
