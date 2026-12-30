using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace N8
{
    internal static class Verification
    {
        private static readonly List<string> results = new List<string>();
        private static string Folder(string[] args)
        {
            int index = Array.IndexOf(args, "--output");
            string path = index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "verification");
            Directory.CreateDirectory(path); return path;
        }
        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            results.Add("PASS " + name);
        }
        private static void Reject(Action action, string name)
        {
            bool rejected = false;
            try { action(); } catch (ArgumentException) { rejected = true; } catch (FormatException) { rejected = true; }
            Check(rejected, name);
        }
        /// <summary>Deterministic made-up CGM trace, one reading every 5 minutes. Identical in android/.../TrendTest.kt, so both fits can be compared exactly.</summary>
        internal static List<Reading> Synthetic(int days)
        {
            var list = new List<Reading>();
            ulong s = 12345;
            Func<double> next = delegate { s = unchecked(s * 6364136223846793005UL + 1442695040888963407UL); return (s >> 11) / 9007199254740992.0 - 0.5; };
            double g = 120, v = 0;
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < days * 288; i++)
            {
                v = 0.9 * v + 0.6 * next() - 0.002 * (g - 130);
                g = Math.Max(45, Math.Min(380, g + 5 * v));
                list.Add(new Reading { Mgdl = (int)Math.Floor(g + 6 * next() + 0.5), Time = t0.AddMinutes(5 * i) });
            }
            return list;
        }
        private static void HorizonChecks(DateTimeOffset now)
        {
            Func<int[], List<Reading>> trace = values => values.Select((v, k) => new Reading { Mgdl = v, Time = now.AddMinutes(-5 * k) }).ToList();
            var saved = LearnedEstimate.Current;
            try
            {
                LearnedEstimate.Current = null;
                var flat = trace(new[] { 120, 120, 120, 120, 120, 120 }); TrendModel.Apply(flat);
                var r = flat[0];
                Check(r.Ahead != null && r.Ahead.All(a => a != null && Math.Abs(a.Value - 120) < 2), "Damped trend gives 5/10/15-minute estimates; flat stays flat");
                Check(r.AheadHigh[0] - r.AheadLow[0] < r.AheadHigh[1] - r.AheadLow[1] && r.AheadHigh[1] - r.AheadLow[1] < r.AheadHigh[2] - r.AheadLow[2] && r.AheadHigh[2] - r.AheadLow[2] < r.ForecastHigh - r.ForecastLow, "Ranges widen with the horizon");
                var fall = trace(new[] { 150, 156, 162, 168, 174, 180 }); TrendModel.Apply(fall);
                Check(fall[0].Ahead[0] < 150 && fall[0].Ahead[0] > fall[0].Ahead[1] && fall[0].Ahead[1] > fall[0].Ahead[2] && fall[0].Ahead[2] > fall[0].Forecast, "A fall projects lower at each longer horizon");

                // Near a low the damped trend is shown even with a fit in use.
                var withFit = TrendModel.Default.Copy(); withFit.Model = LearnedEstimate.Reference;
                var dampedOnly = TrendModel.Default.Copy(); dampedOnly.Learned = false;
                var near1 = trace(new[] { 95, 95, 95, 95, 95, 95 }); var near2 = trace(new[] { 95, 95, 95, 95, 95, 95 });
                TrendModel.Apply(near1, withFit); TrendModel.Apply(near2, dampedOnly);
                Check(near1[0].Forecast == near2[0].Forecast && near1[0].ForecastLow == near2[0].ForecastLow, "At 100 or below the damped trend is shown, not the fitted estimate");
                var c = trace(new[] { 150, 150, 150, 150, 150, 150 }); var d = trace(new[] { 150, 150, 150, 150, 150, 150 });
                TrendModel.Apply(c, withFit); TrendModel.Apply(d, dampedOnly);
                Check(c[0].Forecast != d[0].Forecast && c[0].Ahead[0] == d[0].Ahead[0], "Above 100 the fit is shown at 20 minutes; a fit without short horizons leaves 5/10/15 damped");
                var shortModel = new FittedModel { Coefficients = LearnedEstimate.Reference.Coefficients, Low10 = LearnedEstimate.Reference.Low10, High90 = LearnedEstimate.Reference.High90,
                    Short = new[] { new HorizonFit { Minutes = 5, Coefficients = new double[] { 10, 0, 0, 0, 0, 0, 0, 0 }, Low10 = new double[] { -5, -5, -5, -5 }, High90 = new double[] { 5, 5, 5, 5 } } } };
                withFit.Model = shortModel;
                var e = trace(new[] { 150, 150, 150, 150, 150, 150 }); TrendModel.Apply(e, withFit);
                Check(Math.Abs(e[0].Ahead[0].Value - 160) < 0.01 && e[0].AheadLow[0] < 160 && Math.Abs(e[0].Ahead[1].Value - d[0].Ahead[1].Value) < 0.01, "A 5-minute fit is used at 5 minutes only");
                Check(shortModel.ShortFor(5) != null && shortModel.ShortFor(10) == null && new HorizonFit { Minutes = 20, Coefficients = shortModel.Short[0].Coefficients, Low10 = shortModel.Short[0].Low10, High90 = shortModel.Short[0].High90 }.IsValid() == false, "Short fits are looked up by minutes and must be under 20");
                string root = Path.Combine(Path.GetTempPath(), "n8-short-fit-" + Guid.NewGuid().ToString("N"));
                try
                {
                    FittedModelStore.Save(root, shortModel);
                    var back = FittedModelStore.Load(root);
                    Check(back != null && back.ShortFor(5) != null && back.ShortFor(5).Coefficients[0] == 10, "Short fits save and load back");
                    File.WriteAllText(Path.Combine(root, FittedModelStore.FileName), new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(LearnedEstimate.Reference).Replace(",\"Short\":null", ""));
                    var old = FittedModelStore.Load(root);
                    Check(old != null && old.Short == null && old.ShortFor(5) == null, "A fit saved before 1.5.0 (no short fits) still loads");
                }
                finally { try { Directory.Delete(root, true); } catch (IOException) { } }
                Func<bool, double, double?, bool, ModelFitter.Result> res = (usable, fitted, current, hasShort) => new ModelFitter.Result
                { Usable = usable, CurrentMiss = current, Model = new FittedModel { FittedMiss = fitted, DampedMiss = 17, Short = hasShort ? shortModel.Short : null } };
                Check(ModelFitter.Decide(res(true, 15.6, 15.5, true), LearnedEstimate.Reference) == ModelFitter.AutoAction.Use && ModelFitter.Decide(res(true, 15.8, 15.5, true), LearnedEstimate.Reference) == ModelFitter.AutoAction.Keep,
                    "Automatic refit may replace a pre-1.5.0 fit with one that adds short horizons if at most 0.2 worse");
                var fit = ModelFitter.Fit(Verification.Synthetic(21));
                Check(fit.Model != null && (fit.Model.Short == null || fit.Model.Short.All(s => s.IsValid() && Reading.ShortHorizons.Contains(s.Minutes) && s.FittedMiss < s.DampedMiss)), "Fit keeps only short-horizon fits that beat the damped trend");
            }
            finally { LearnedEstimate.Current = saved; }

            // Forecast log: new columns, old rows, header migration, arrival.
            var row = new Reading { Mgdl = 100, Time = now, Forecast = 110, ForecastLow = 100, ForecastHigh = 120, Seen = now.AddSeconds(20), Ahead = new double?[] { 102, 105, 108 }, AheadLow = new double?[] { 98, 99, 100 }, AheadHigh = new double?[] { 106, 111, 116 } };
            string line = ForecastLog.Row.Format(row, new InsulinStatus { Iob = 1.5, Fetched = now.AddMinutes(-3) }, now.AddMinutes(-40));
            ForecastLog.Row parsed;
            Check(line.Split(',').Length == ForecastLog.Columns && ForecastLog.Header.Split(',').Length == ForecastLog.Columns && ForecastLog.Row.TryParse(line, out parsed) &&
                parsed.Seen == now.AddSeconds(20) && parsed.Ahead[3] == 105 && parsed.Iob == 1.5 && parsed.PumpData == now.AddMinutes(-40), "Forecast log row carries arrival, 5/10/15-minute estimates and IOB");
            Check(ForecastLog.Row.TryParse("2026-12-01T10:00:00Z,120,125.0,110.0,140.0,130.0", out parsed) && parsed.Mgdl == 120 && parsed.Seen == null && parsed.Ahead == null, "Forecast log still reads rows written before 1.5.0");
            Check(!ForecastLog.Row.TryParse("2026-12-01T10:00:00Z,120,125.0", out parsed), "Forecast log rejects short rows");
            string logRoot = Path.Combine(Path.GetTempPath(), "n8-log-migrate-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(logRoot);
                string path = Path.Combine(logRoot, ForecastLog.FileName);
                File.WriteAllLines(path, new[] { ForecastLog.OldHeader, now.AddHours(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") + ",120,125.0,110.0,140.0,130.0" });
                var log = new ForecastLog(logRoot);
                log.Record(row);
                var lines = File.ReadAllLines(path);
                Check(lines.Length == 3 && lines[0] == ForecastLog.Header && lines[1].Split(',').Length == 6 && lines[2].Split(',').Length == ForecastLog.Columns, "Old forecast log gets the new header and keeps its rows");
            }
            finally { try { Directory.Delete(logRoot, true); } catch (IOException) { } }
            var arrivals = new List<string> { ForecastLog.Header };
            int[] delays = { 10, 20, 30, 40, 400, 15, 25, 35, 45, 620 };
            for (int i = 0; i < delays.Length; i++)
                arrivals.Add(ForecastLog.Row.Format(new Reading { Mgdl = 100, Time = now.AddMinutes(5 * i), Seen = now.AddMinutes(5 * i).AddSeconds(delays[i]) }));
            arrivals.Add("2026-12-01T10:00:00Z,120,125.0,110.0,140.0,130.0");
            string arrival = ForecastLog.ArrivalReport(arrivals);
            Check(arrival.Contains("(10 readings)") && arrival.Contains("median 35 s") && arrival.Contains("2 (20.0%) more than 5 minutes late"), "Arrival report: median delay and late readings");
            Check(ForecastLog.ArrivalReport(null) == "" && ForecastLog.ArrivalReport(new[] { ForecastLog.OldHeader, "2026-12-01T10:00:00Z,120,,,," }) == "", "Arrival report is empty without arrival times");

            // Evaluation harness.
            var points = Evaluation.Points(Verification.Synthetic(21));
            Check(points.Count > 5000 && points.All(p => p.Window[0].Time == p.T && p.Window.All(w => w.Time <= p.T)), "Evaluation inputs use only readings at or before each moment");
            Evaluation.Predict(points, LearnedEstimate.Reference);
            var scores = Evaluation.Scores(points);
            bool sameN = true;
            for (int h = 0; h < Evaluation.Horizons.Length; h++)
            {
                var ns = Enumerable.Range(0, Evaluation.ModelNames.Length).Select(m => scores[m, h].N).Where(n => n > 0).Distinct().ToList();
                sameN &= ns.Count == 1 && ns[0] > 4000;
            }
            Check(sameN, "Evaluation scores every model on the same moments at each horizon");
            var flatPoints = Evaluation.Points(Enumerable.Range(0, 300).Select(k => new Reading { Mgdl = 140, Time = now.AddMinutes(5 * k) }).ToList());
            Check(flatPoints.Count > 0 && flatPoints.All(p => p.Ar2Mid.All(m => Math.Abs(m - 140) < 1e-9)), "AR2 keeps a flat 140 at 140");
            string report = Evaluation.Report(Verification.Synthetic(21), null, null);
            Check(Evaluation.Horizons.All(h => report.Contains("== " + h + " minutes ahead")) && report.Contains("no arrival times"), "Evaluation report covers 5, 10, 15 and 20 minutes");

            // Metrics per horizon.
            var state = new DisplayState { Reading = new Reading { Mgdl = 150, Time = now.AddMinutes(-1), Forecast = 160, ForecastLow = 140, ForecastHigh = 180, Ahead = new double?[] { 152, 155, 158 }, AheadLow = new double?[] { 145, 144, 143 }, AheadHigh = new double?[] { 159, 166, 173 } } };
            string text = MetricsSnapshot.From(state, new Settings(), now).Render(now, "1.5.0.0");
            Check(text.Contains("\nn8_estimate_mgdl{minutes=\"5\"} 152\n") && text.Contains("\nn8_estimate_low_mgdl{minutes=\"10\"} 144\n") && text.Contains("\nn8_estimate_high_mgdl{minutes=\"15\"} 173\n") &&
                text.Contains("\nn8_estimate_mgdl{minutes=\"20\"} 160\n") && text.Contains("\nn8_estimate_20m_mgdl 160\n") && System.Text.RegularExpressions.Regex.Matches(text, "# TYPE n8_estimate_mgdl ").Count == 1, "Metrics: estimates at 5, 10, 15 and 20 minutes");
        }
        private static void FitChecks(string folder)
        {
            var fit = ModelFitter.Fit(Synthetic(21));
            Check(fit.Model != null && fit.Model.IsValid() && fit.Samples > 5000 && fit.Days > 20, "Fit runs on three weeks of readings and gives a plausible model");
            Check(fit.Model != null && Math.Abs(fit.Model.FittedMiss - fit.Model.DampedMiss) < 50 && fit.Model.WeeksBetter >= 0 && fit.Model.WeeksBetter <= 4, "Fit scores itself on weeks it was not fitted on");
            var shortFit = ModelFitter.Fit(Synthetic(10));
            Check(!shortFit.Usable && shortFit.Reason.StartsWith("Not enough history"), "Fit refuses under two weeks of history");
            Check(!ModelFitter.Fit(new List<Reading>()).Usable, "Fit refuses no history");
            var root = Path.Combine(folder, "fit-profile");
            FittedModelStore.Save(root, LearnedEstimate.Reference);
            var back = FittedModelStore.Load(root);
            Check(back != null && back.IsValid() && back.Coefficients[1] == LearnedEstimate.Reference.Coefficients[1] && back.Fitted != null, "Saved fit loads back");
            File.WriteAllText(Path.Combine(root, FittedModelStore.FileName), "{\"Coefficients\":[1,2]}");
            Check(FittedModelStore.Load(root) == null, "A damaged saved fit is ignored (damped trend shown)");
            FittedModelStore.Delete(root);
            Check(FittedModelStore.Load(root) == null, "Deleted fit is gone");
            AutoRefitChecks(root, fit);
            if (fit.Model != null)
                File.WriteAllText(Path.Combine(folder, "synthetic-fit.txt"), string.Join(" ", fit.Model.Coefficients.Select(c => c.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture))) + "\r\n" +
                    string.Join(" ", fit.Model.Low10.Concat(fit.Model.High90).Select(c => c.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))) + "\r\n" + fit.Samples + " " + fit.Model.FittedMiss + " " + fit.Model.DampedMiss + " " + fit.Model.WeeksBetter + "\r\n");
        }
        private static void AutoRefitChecks(string root, ModelFitter.Result fit)
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            Check(ModelFitter.RefitDue(now, null, null) && ModelFitter.RefitDue(now, now.AddDays(-8), null) && !ModelFitter.RefitDue(now, now.AddDays(-5), null) &&
                !ModelFitter.RefitDue(now, now.AddDays(-40), now.AddDays(-5)) && ModelFitter.RefitDue(now, null, now.AddDays(-1.5)) && !ModelFitter.RefitDue(now, null, now.AddHours(-12)),
                "Automatic refit: weekly from the newer of the fit date and the last check; daily until a first fit");
            Func<bool, double, double?, double, ModelFitter.Result> r = (usable, fitted, current, damped) => new ModelFitter.Result
            { Usable = usable, CurrentMiss = current, Model = new FittedModel { FittedMiss = fitted, DampedMiss = damped } };
            var inUse = LearnedEstimate.Reference;
            Check(ModelFitter.Decide(r(true, 15, null, 17), null) == ModelFitter.AutoAction.Use, "Automatic refit uses a passing fit when none is in use");
            Check(ModelFitter.Decide(r(true, 15, 15.5, 17), inUse) == ModelFitter.AutoAction.Use && ModelFitter.Decide(r(true, 15.6, 15.5, 17), inUse) == ModelFitter.AutoAction.Keep, "Automatic refit replaces the fit in use only when no worse on the same readings");
            Check(ModelFitter.Decide(r(false, 17, 16, 17), inUse) == ModelFitter.AutoAction.Keep && ModelFitter.Decide(r(false, 17, null, 17), null) == ModelFitter.AutoAction.Keep, "Automatic refit never uses a fit that failed its checks");
            Check(ModelFitter.Decide(r(false, 18, 19, 17), inUse) == ModelFitter.AutoAction.Revert && ModelFitter.Decide(r(true, 16.9, 17.5, 17), inUse) == ModelFitter.AutoAction.Use, "Automatic refit drops a fit that no longer beats the damped trend");
            Check(ModelFitter.Decide(new ModelFitter.Result { Reason = "Not enough history" }, inUse) == ModelFitter.AutoAction.Keep && ModelFitter.Decide(null, inUse) == ModelFitter.AutoAction.Keep, "Automatic refit changes nothing without enough history");
            var scored = ModelFitter.Fit(Synthetic(21), inUse);
            Check(scored.CurrentMiss != null && scored.CurrentMiss > 0 && scored.CurrentMiss < 100 && fit.CurrentMiss == null, "Fit scores the fit in use on the same readings");
            Check(AutoRefitLog.LastCheck(root) == null, "No refit check recorded yet");
            AutoRefitLog.Append(root, now, ModelFitter.AutoAction.Keep, scored);
            AutoRefitLog.Append(root, now.AddDays(1), ModelFitter.AutoAction.Use, scored);
            var logged = File.ReadAllText(Path.Combine(root, AutoRefitLog.FileName));
            Check(AutoRefitLog.LastCheck(root) == now.AddDays(1) && logged.Contains("\tUse\t") && !logged.Contains("sgv"), "Refit log records the decision and numbers, not readings");
            File.Delete(Path.Combine(root, AutoRefitLog.FileName));
        }
        public static int Run(string[] args)
        {
            string folder = Folder(args);
            try
            {
                Check(Credentials.ValidateServer("https://test.ns.gluroo.com/") == "https://test.ns.gluroo.com", "Normalize genuine Gluroo origin");
                Check(Credentials.ValidateServer("https://My.Nightscout.example:8443/cgm/") == "https://my.nightscout.example:8443/cgm" && Credentials.ValidateServer("https://ns.example.org") == "https://ns.example.org", "Any HTTPS Nightscout site, with port or path prefix, normalized");
                Check(Credentials.IsGluroo("https://test.ns.gluroo.com") && !Credentials.IsGluroo("https://test.ns.gluroo.com.evil.test") && !Credentials.IsGluroo("https://ns.example.org") && Credentials.SourceName("https://ns.example.org") == "Nightscout", "Gluroo addresses recognized; others are asked to confirm");
                foreach (string url in new[] { "http://test.ns.gluroo.com", "http://ns.example.org", "ftp://ns.example.org", "https://secret@test.ns.gluroo.com", "https://test.ns.gluroo.com?token=secret", "https://ns.example.org/?token=secret", "https://test.ns.gluroo.com/api/v1/", "https://ns.example.org/cgm/api", "https://ns.example.org/a%2Fb", "https://test.ns.gluroo.com/#secret", "not a url" })
                    Reject(delegate { Credentials.ValidateServer(url); }, "Reject unsafe origin: " + url.Replace("secret", "example"));
                string header = Credentials.Header("test", false);
                Check(header == "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3", "SHA-1 header matches known vector");
                Check(Credentials.Header(header.ToUpperInvariant(), true) == header, "Pasted SHA-1 header is not hashed again");
                Reject(delegate { Credentials.Header("", false); }, "Empty token rejected");
                Reject(delegate { Credentials.Header("not-hex", true); }, "Malformed SHA-1 rejected");
                string token = Credentials.AccessToken(" readable-0123456789abcdef ");
                Check(token == "token:readable-0123456789abcdef" && Credentials.IsToken(token) && Credentials.Credential(token) == token && !Credentials.IsToken(header), "Access token kept apart from the api-secret header");
                Check(Credentials.Unprotect(Credentials.Protect(token)) == token, "Access token survives DPAPI round trip");
                Reject(delegate { Credentials.AccessToken("has space"); }, "Access token with a space rejected");
                Reject(delegate { Credentials.AccessToken("https://ns.example.org/?token=x"); }, "Pasted URL is not taken as an access token");
                Reject(delegate { Credentials.Credential("token:"); }, "Empty stored access token rejected");
                string protectedValue = Credentials.Protect(header);
                Check(protectedValue != header && Credentials.Unprotect(protectedValue) == header, "Windows CurrentUser DPAPI round trip");
                var settings = new Settings { Server = "https://test.ns.gluroo.com", ProtectedCredential = protectedValue, X = -123, Mmol = true };
                var store = new SettingsStore(Path.Combine(folder, "test-profile")); store.Save(settings); store.Save(settings);
                var loaded = store.Load();
                Check(loaded.X == -123 && loaded.Mmol && Credentials.Unprotect(loaded.ProtectedCredential) == header, "Atomic settings replacement and encrypted credential round trip");
                Check(!File.ReadAllText(store.FilePath).Contains(header), "Credential absent from plaintext settings");
                loaded.PollSeconds = 1; loaded.ScalePercent = 900; loaded.StaleMinutes = -1; loaded.Validate();
                Check(loaded.PollSeconds == 120 && loaded.ScalePercent == 200 && loaded.StaleMinutes == 5, "Out-of-range settings clamped");
                var horizonStore = new SettingsStore(Path.Combine(folder, "test-horizon"));
                horizonStore.Save(new Settings { EstimateMinutes = 10 });
                bool keeps10 = horizonStore.Load().EstimateMinutes == 10;
                File.WriteAllText(horizonStore.FilePath, "{\"X\":5,\"Y\":5}", new System.Text.UTF8Encoding(false));
                bool oldDefaults20 = horizonStore.Load().EstimateMinutes == 20;
                var odd = new Settings { EstimateMinutes = 7 }; odd.Validate();
                var zero = new Settings { EstimateMinutes = 0 }; zero.Validate();
                Check(new Settings().EstimateMinutes == 20 && keeps10 && oldDefaults20 && odd.EstimateMinutes == 20 && zero.EstimateMinutes == 20, "Estimate horizon setting: default 20, saved choice kept, older or invalid settings fall back to 20");
                var oldPump = horizonStore.Load(); var offPump = new Settings { PumpAlertMinutes = -1 }; offPump.Validate(); var oddPump = new Settings { PumpAlertMinutes = 45 }; oddPump.Validate();
                Check(new Settings().PumpAlertMinutes == 90 && oldPump.PumpAlertMinutes == 90 && !oldPump.PumpAlertAtNight && offPump.PumpAlertMinutes == -1 && oddPump.PumpAlertMinutes == 90,
                    "Pump data late notice: on at 90 minutes for new and earlier settings, off kept, held overnight by default");
                var now = new DateTimeOffset(2026, 10, 15, 18, 0, 0, TimeSpan.Zero);
                const long ms = 1792086900000; // 2026-10-15 17:55 UTC
                string sample = "[{\"sgv\":142,\"date\":" + ms + ",\"direction\":\"Flat\",\"trend\":1,\"type\":\"sgv\",\"device\":\"gluroo\"}]";
                var reading = Reading.Parse(sample, now);
                Check(reading.Mgdl == 142 && reading.Arrow == "→", "Prefer documented direction over numeric trend");
                Check(reading.Time == new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(ms), "Epoch milliseconds retained as measurement timestamp");
                Check(reading.Value(true) == "7.9", "mg/dL to mmol/L display conversion");
                Check(Reading.Parse("[{\"sgv\":100,\"dateString\":\"2026-10-15T13:55:00-04:00\",\"trend\":7}]", now).Arrow == "↓↓", "ISO offset timestamp and Gluroo trend fallback");
                for (int trend = 1; trend <= 7; trend++)
                    Check(Reading.Parse("[{\"sgv\":100,\"date\":" + ms + ",\"trend\":" + trend + "}]", now).Arrow != "?", "Gluroo numeric trend " + trend);
                Check(Reading.Parse("[{\"sgv\":100,\"mills\":" + ms + "}]", now).Arrow == "?", "Unknown trend never rendered as flat");
                Check(Reading.Parse("[]", now) == null, "Empty API result is distinct from a zero reading");
                var display = new DisplayState(); display.Accept(reading);
                display.Accept(new Reading { Mgdl = 999, Time = reading.Time.AddMinutes(-1) });
                Check(display.Reading == reading, "Older server result never replaces last known reading");
                display.Accept(null); Check(display.Reading == reading, "Empty result retains last known reading and timestamp");
                Reject(delegate { Reading.Parse("<html>bad gateway</html>", now); }, "Malformed JSON rejected as incompatible response");
                Reject(delegate { Reading.Parse("{\"error\":\"x\"}", now); }, "Unexpected response shape rejected");
                Reject(delegate { Reading.Parse("[{\"sgv\":0,\"date\":" + ms + "}]", now); }, "Invalid glucose rejected");
                Reject(delegate { Reading.Parse("[{\"sgv\":100}]", now); }, "Missing timestamp rejected");
                Reject(delegate { Reading.Parse("[{\"sgv\":100,\"dateString\":\"2099-01-01T00:00:00Z\"}]", now); }, "Future timestamp rejected");
                Check(Reading.Parse("[{\"sgv\":90,\"date\":" + (ms - 60000) + "},{\"sgv\":110,\"date\":" + ms + "}]", now).Mgdl == 110, "Newest valid reading selected independent of order");
                Func<int[], int, string> series = delegate(int[] values, int stepMinutes)
                {
                    // values[0] is newest
                    var parts = new List<string>();
                    for (int i = 0; i < values.Length; i++) parts.Add("{\"sgv\":" + values[i] + ",\"date\":" + (ms - i * stepMinutes * 60000L) + "}");
                    return "[" + string.Join(",", parts) + "]";
                };
                // The estimate checks below use the developer's reference fit; without a fit everyone sees the damped trend (checked after).
                LearnedEstimate.Current = LearnedEstimate.Reference;
                var rising = Reading.Parse(series(new[] { 130, 120, 110, 100, 90, 80 }, 5), now);
                Check(rising.Delta == 10 && rising.DeltaText(false) == "+10", "Delta is change since previous reading");
                Check(rising.LinearForecast.HasValue && Math.Abs(rising.LinearForecast.Value - 170) < 0.01, "Straight line: steady rise of 2 mg/dL/min projects +40 in 20 minutes");
                Check(rising.Forecast > 145 && rising.Forecast < 170, "Damped trend projects less than the straight line on a steady rise");
                Check(rising.ForecastLow < rising.Forecast && rising.Forecast < rising.ForecastHigh && rising.ForecastHigh - rising.ForecastLow < 90, "Range brackets the estimate and stays reasonable (fitted: about 80 wide at 2+ mg/dL/min)");
                Check(rising.Rate > 1.6 && rising.Rate < 2.2, "Filtered rate near 2 mg/dL/min");
                Check(rising.ForecastText(true) != null && rising.DeltaText(true) == "+0.6" && rising.RangeText(true).Contains("–"), "Delta and range convert to mmol/L");
                Check(System.Text.RegularExpressions.Regex.IsMatch(rising.EstimateText(false), @"\Aest\. ~\d+ \(\d+–\d+\) in 20m\z"), "Estimate shows the middle first, then the range");
                double? m10, lo10, hi10;
                Check(rising.EstimateAt(10, out m10, out lo10, out hi10) && m10 == rising.Ahead[1] && lo10 == rising.AheadLow[1] && hi10 == rising.AheadHigh[1] &&
                    rising.EstimateText(false, 10) == "est. ~" + Math.Round(m10.Value) + " (" + Math.Round(lo10.Value) + "–" + Math.Round(hi10.Value) + ") in 10m" &&
                    rising.EstimateText(false, 20) == rising.EstimateText(false), "Chosen horizon shows its own estimate and range, labelled");
                Check(System.Text.RegularExpressions.Regex.IsMatch(rising.EstimateText(true, 5), @"\Aest\. ~\d+\.\d \(\d+\.\d–\d+\.\d\) in 5m\z") && rising.EstimateText(false, 7) == null, "Short horizon in mmol/L; unknown horizon shows nothing");
                var falling = Reading.Parse(series(new[] { 60, 75, 90, 105, 120 }, 5), now);
                Check(falling.DeltaText(false) == "-15" && falling.ForecastText(false) == "<40" && falling.RangeText(false).StartsWith("<40"), "Projection below CGM range shown as <40");
                Check(falling.LowInMinutes == null, "No low notice once already below 70");
                Check(Reading.Parse(series(new[] { 100, 100, 100, 100 }, 5), now).DeltaText(false) == "+0", "Flat delta");
                Check(Reading.Parse(series(new[] { 110, 100 }, 10), now).Delta == 5, "Delta normalized to 5 minutes across a missed reading");
                var gapped = Reading.Parse(series(new[] { 110, 100 }, 15), now);
                Check(gapped.Delta == null && gapped.Forecast == null && gapped.LinearForecast == null, "No delta or forecast across a long gap");
                Check(Reading.Parse(series(new[] { 110, 105 }, 5), now).Forecast == null, "Forecast needs at least three readings over ten minutes");
                Check(Reading.Parse("[{\"sgv\":110,\"date\":" + ms + "},{\"sgv\":105,\"date\":" + (ms - 600000) + "},{\"sgv\":100,\"date\":" + (ms - 1500000) + "}]", now).Forecast == null, "Forecast window stops at a gap over 7.5 minutes");
                var noisy = Reading.Parse(series(new[] { 100, 140, 95, 135 }, 5), now);
                Check(noisy.Forecast == null && noisy.LinearForecast == null && noisy.Noisy, "Noisy trace suppresses forecast and is flagged");
                var flat80 = Reading.Parse(series(new[] { 80, 80, 81, 80, 79, 80 }, 5), now);
                Check(flat80.LowInMinutes == null && flat80.HighInMinutes == null && flat80.Forecast > 78 && flat80.Forecast < 95, "Flat at 80: no threshold notice; fitted estimate drifts up slightly");
                var slide = Reading.Parse(series(new[] { 95, 100, 105, 110, 115, 120 }, 5), now);
                Check(slide.LowInMinutes == null && !slide.LowNow, "Gentle 1 mg/dL/min drift from 95 gives no notice (backtest: mostly false alarms)");
                var drop = Reading.Parse(series(new[] { 105, 120, 135, 150, 165, 180 }, 5), now);
                Check(drop.LowInMinutes >= 5 && drop.LowInMinutes <= 30 && drop.ThresholdText(false).StartsWith("Heading below 70 in ~"), "Falling 3 mg/dL/min from 105 warns of a coming low");
                var nearLow = Reading.Parse(series(new[] { 84, 88, 92, 96, 100, 104 }, 5), now);
                Check(nearLow.LowNow && nearLow.ThresholdText(false) == "Low possible now · check finger stick", "CGM at 84 and falling asks for a finger stick");
                var risingLow = Reading.Parse(series(new[] { 68, 60, 55, 52 }, 5), now);
                Check(!risingLow.LowNow && risingLow.LowInMinutes == null, "Recovering from a low gives no notice");
                var climb = Reading.Parse(series(new[] { 235, 225, 215, 205, 195, 185 }, 5), now);
                Check(climb.HighInMinutes >= 3 && climb.HighInMinutes <= 15 && climb.LowInMinutes == null && climb.ThresholdText(false).StartsWith("Above 250"), "Climbing 2 mg/dL/min from 235 notes a coming high");
                var easing = Reading.Parse(series(new[] { 100, 104, 112, 124, 138, 154 }, 5), now);
                Check(!easing.Noisy && easing.Forecast > 70 && easing.Forecast < 100, "A fast fall that is easing is not mistaken for noise");
                var smooth = Reading.Parse(series(new[] { 100, 110, 120, 130, 140, 150 }, 5), now);
                var uneven = Reading.Parse(series(new[] { 100, 100, 111, 111, 128, 150 }, 5), now);
                double m1, l1, h1, m4, l4, h4;
                var unevenWindow = Reading.ParseAll(series(new[] { 100, 100, 111, 111, 128, 150 }, 5), now);
                LearnedEstimate.Estimate(LearnedEstimate.Reference, unevenWindow, -2, 1, out m1, out l1, out h1); LearnedEstimate.Estimate(LearnedEstimate.Reference, unevenWindow, -2, 4, out m4, out l4, out h4);
                Check(!uneven.Noisy && uneven.Forecast != null && m1 == m4 && h4 - l4 > 1.9 * (h1 - l1), "Uneven fall keeps the estimate; rough readings widen the range");
                var steady = Reading.Parse(series(new[] { 120, 120, 120, 120, 120, 120 }, 5), now);
                Check(steady.Forecast > 118 && steady.Forecast < 128 && steady.ForecastLow < 105 && steady.ForecastHigh > 135, "Fitted estimate: flat at 120 stays near 120 with a range of about -19 to +22");
                var dampedOnly = TrendModel.Default.Copy(); dampedOnly.Learned = false;
                var highFlat = Reading.Parse(series(new[] { 260, 260, 260, 260, 260, 260 }, 5), now);
                Check(highFlat.Forecast < 255 && Reading.AnalyzeNewest(Reading.ParseAll(series(new[] { 260, 260, 260, 260, 260, 260 }, 5), now), dampedOnly).Forecast > 259, "Fitted estimate expects a flat high to come down; the damped trend alone does not");
                // Sensor-quality flags pause the estimate text only.
                Check(!rising.Quality.Flagged && rising.Quality.Code == "ok", "Steady 10 mg/dL steps raise no quality flag");
                var stepUp = Reading.Parse(series(new[] { 222, 218, 160, 160, 158, 157 }, 5), now);
                Check(stepUp.Quality.Kind == SensorQuality.Kind.Jump && stepUp.Quality.Size == 58 && stepUp.EstimateText(false) == "est. paused · sudden +58 step" &&
                    stepUp.EstimateText(true, 10) == "est. paused · sudden +3.2 step", "A +58 step pauses the estimate and says why, in either unit");
                var oldStep = Reading.Parse(series(new[] { 200, 200, 200, 200, 200, 200, 200, 200, 150 }, 5), now);
                Check(!oldStep.Quality.Flagged && oldStep.EstimateText(false).StartsWith("est. ~"), "A step more than 30 minutes back no longer pauses the estimate");
                var stepDown = Reading.Parse(series(new[] { 92, 90, 135, 138, 140, 142 }, 5), now);
                Check(stepDown.Quality.Kind == SensorQuality.Kind.Jump && stepDown.Quality.Size == -45 && stepDown.EstimateText(false) == "est. paused · sudden −45 step", "A sudden drop pauses the estimate");
                var drop45 = Reading.Parse(series(new[] { 75, 120, 125, 128, 130, 131 }, 5), now);
                Check(drop45.Quality.Kind == SensorQuality.Kind.Jump && drop45.LowNow == (drop45.Mgdl <= TrendModel.CheckBelow && drop45.Rate <= TrendModel.Default.LowWarnRate), "Quality flag never suppresses the finger-stick notice");
                var resumed = Reading.Parse("[{\"sgv\":140,\"date\":" + ms + "},{\"sgv\":138,\"date\":" + (ms - 300000) + "},{\"sgv\":136,\"date\":" + (ms - 600000) + "},{\"sgv\":120,\"date\":" + (ms - 600000 - 49 * 60000) + "}]", now);
                Check(resumed.Quality.Kind == SensorQuality.Kind.Resumed && resumed.EstimateText(false) == "est. paused · readings resumed after 49m gap", "Readings after a 49-minute gap pause the estimate (new sensor or signal loss)");
                var shortGap = Reading.Parse("[{\"sgv\":140,\"date\":" + ms + "},{\"sgv\":138,\"date\":" + (ms - 300000) + "},{\"sgv\":136,\"date\":" + (ms - 600000) + "},{\"sgv\":130,\"date\":" + (ms - 600000 - 15 * 60000) + "}]", now);
                Check(!shortGap.Quality.Flagged, "A 15-minute gap is not flagged");
                var high = Reading.Parse(series(new[] { 401, 398, 392, 385 }, 5), now);
                Check(high.Quality.Kind == SensorQuality.Kind.AboveRange && high.EstimateText(false) == "est. paused · above sensor range", "Above the sensor range pauses the estimate");
                Check(SensorQuality.Assess(null).Code == "ok" && SensorQuality.Assess(new List<Reading>()).Code == "ok", "Quality check with no readings is ok");
                LearnedEstimate.Current = null;
                Check(Reading.Parse(series(new[] { 260, 260, 260, 260, 260, 260 }, 5), now).Forecast > 259, "Without a fit, the shown estimate is the damped trend (the default for everyone)");
                FitChecks(folder);
                HorizonChecks(now);
                var logLines = new List<string> { ForecastLog.Header };
                for (int i = 0; i < 40; i++)
                {
                    // Readings every 5 minutes rising 5 each; every estimate says +15 from now with a range of ±10.
                    int value = 100 + 5 * i; var t = now.AddMinutes(-200 + 5 * i);
                    logLines.Add(ForecastLog.Row.Format(new Reading { Mgdl = value, Time = t, Forecast = value + 15, ForecastLow = value + 5, ForecastHigh = value + 25, LinearForecast = value + 25 }));
                }
                var score = ForecastLog.Score.From(logLines, now, 7);
                Check(score.Checked == 36 && score.Compared == 36 && Math.Abs(score.DampedError - 5) < 0.01 && Math.Abs(score.LinearError - 5) < 0.01 && score.InRange == 36, "Forecast log pairs each estimate with the reading 20 minutes later");
                Check(ForecastLog.Score.From(logLines, now.AddDays(30), 7).Checked == 0, "Forecast log ignores estimates older than the report window");
                string logRoot = Path.Combine(Path.GetTempPath(), "n8-forecast-test-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var testLog = new ForecastLog(logRoot);
                    var withMs = new Reading { Mgdl = 100, Time = new DateTimeOffset(2026, 11, 26, 19, 38, 49, 765, TimeSpan.Zero) };
                    Check(testLog.Record(withMs) && !testLog.Record(withMs) && !new ForecastLog(logRoot).Record(withMs), "Forecast log writes each reading once, also after restart");
                    Check(File.ReadAllLines(testLog.FilePath).Length == 2 && File.ReadAllLines(testLog.FilePath)[0] == ForecastLog.Header, "Forecast log has a header and one row");
                }
                finally { try { Directory.Delete(logRoot, true); } catch (IOException) { } }
                var duplicated = Reading.Parse("[{\"sgv\":120,\"date\":" + ms + "},{\"sgv\":120,\"date\":" + (ms - 5000) + "},{\"sgv\":110,\"date\":" + (ms - 300000) + "}]", now);
                Check(duplicated.Delta == 10, "Duplicate uploads of one reading ignored for delta");
                Check(Reading.Parse("[{\"sgv\":100,\"date\":" + ms + "}]", now).Delta == null, "Single reading has no delta");
                var treatments = TreatmentSummary.Parse(SampleTreatments(now), now);
                string treatmentReport = treatments.Report(now);
                Check(treatments.Total == 16 && treatments.TempBasals == 12 && treatments.WithInsulin == 3, "Treatments summary counts record types");
                Check(treatments.MentionsAutomatic >= 1 && treatments.MarkedAutomatic == 1 && treatments.FromTandem == 16, "Treatments summary detects automatic and Tandem records");
                Check(Math.Abs((treatments.Newest.Value - now.AddMinutes(-70)).TotalSeconds) < 1 && treatments.LastHour == 0 && treatments.Last3Hours == 16 && treatments.MedianGapMinutes == 5, "Treatments summary measures data lag and spacing");
                Check(!treatmentReport.Contains("1.37") && !treatmentReport.Contains("0.85") && !treatmentReport.Contains("private note") && !treatmentReport.Contains("parent@example"), "Treatments report omits doses, notes and email addresses");
                Check(treatmentReport.Contains("without anyone entering it") && treatmentReport.Contains("1 h 10 min ago"), "Treatments report explains automatic data and lag");
                var stale = TreatmentSummary.Parse("[{\"eventType\":\"Temp Basal\",\"rate\":1,\"date\":" + (ms - 3 * 3600000L) + "}]", now);
                Check(stale.Report(now).Contains("over 90 minutes"), "Old pump data flagged as lagging");
                var manualOnly = TreatmentSummary.Parse("[{\"eventType\":\"Meal Bolus\",\"insulin\":2,\"created_at\":\"2026-10-15T17:40:00Z\",\"enteredBy\":\"Gluroo\"}]", now);
                Check(manualOnly.TempBasals == 0 && manualOnly.Report(now).Contains("nothing looks automatic"), "Manual-only treatments flagged as not automatic");
                Check(TreatmentSummary.Parse("[]", now).Report(now).Contains("No treatments came back"), "Empty treatments explained");
                Reject(delegate { TreatmentSummary.Parse("{\"status\":401}", now); }, "Unexpected treatments shape rejected");
                var iob = InsulinStatus.Parse("[{\"glurooIob\":1.35,\"glurooCob\":0}]", now);
                Check(iob.Iob == 1.35 && iob.IobText() == "1.35" && iob.Fetched == now, "Gluroo IOB parsed from devicestatus");
                Check(InsulinStatus.Parse("{\"glurooIob\":\"0\",\"glurooCob\":0}", now).IobText() == "0.00", "IOB accepted as object and string, zero kept as zero");
                Check(InsulinStatus.Parse("[{\"device\":\"loop\"}]", now) == null && InsulinStatus.Parse("[]", now) == null, "Missing IOB is unknown, not zero");
                Reject(delegate { InsulinStatus.Parse("[{\"glurooIob\":500}]", now); }, "Implausible IOB rejected");
                Check(iob.IsShowable(now.AddMinutes(24)) && !iob.IsShowable(now.AddMinutes(25)), "IOB hidden once 25 minutes old");
                string log = "2026-11-20 07:46:09 INFO     New reported tandemsource data. (cur_max_date: 1795177996.0 last_max_date: 1795173821.0)\n" +
                    "2026-11-20 08:36:21 INFO     No new reported tandemsource data. cur_max_date: 2026-11-20T11:00:00+00:00 (63m ago) last_event_time: 2026-11-20T13:46:06.559715+00:00 (50m ago)\n";
                Check(PumpSync.Latest(log) == new DateTimeOffset(2026, 11, 20, 12, 33, 16, TimeSpan.Zero), "Pump data time read from both tconnectsync log formats, newest wins, last_event_time ignored");
                Check(PumpSync.Latest("nothing here") == null && PumpSync.Read(Path.Combine(folder, "no-such-folder")) == null, "Missing tconnectsync log means unknown pump data age");
                string glurooPump = "[{\"eventType\":\"Carb Correction\",\"created_at\":\"2026-10-15T17:58:00Z\",\"enteredBy\":\"parent\"}," +
                    "{\"eventType\":\"Correction Bolus\",\"created_at\":\"2026-10-15T17:59:00Z\",\"enteredBy\":\"parent\"}," +
                    "{\"eventType\":\"Temp Basal\",\"created_at\":\"2026-10-15T17:38:50.000Z\",\"enteredBy\":\"System\"}," +
                    "{\"eventType\":\"Combo Bolus\",\"created_at\":\"2026-10-15T17:20:00Z\",\"enteredBy\":\"System\"}]";
                Check(PumpSync.NewestPumpTreatment(glurooPump, now) == new DateTimeOffset(2026, 10, 15, 17, 38, 50, TimeSpan.Zero), "Gluroo fallback uses newest pump basal/bolus, ignores hand-entered records");
                Check(PumpSync.NewestPumpTreatment("[]", now) == null, "No pump treatments means unknown pump data age");
                {
                    var alert = new PumpAlert();
                    var pumpAt = now.AddMinutes(-95);
                    Check(alert.Check(now, 12, now.AddMinutes(-89), false, now, true, 90, false) == null, "Pump notice: quiet under 90 minutes");
                    Check(alert.Check(now, 12, pumpAt, true, now, true, 90, false) == null, "Pump notice: approximate age (site treatments) waits 30 minutes longer");
                    Check(alert.Check(now, 12, pumpAt, false, now.AddMinutes(-21), true, 90, false) == null && alert.Check(now, 12, pumpAt, false, now, false, 90, false) == null,
                        "Pump notice: never on a stale pump check or a failing connection");
                    Check(alert.Check(now, 12, pumpAt, false, now, true, -1, false) == null, "Pump notice: off means off");
                    Check(alert.Check(now, 23, pumpAt, false, now, true, 90, false) == null && alert.Check(now, 6, pumpAt, false, now, true, 90, false) == null, "Pump notice: held 22:00-07:00 by default");
                    Check(alert.Check(now, 7, pumpAt, false, now, true, 90, false) == 95, "Pump notice: shows at 07:00 when still late");
                    Check(alert.Check(now.AddMinutes(5), 7, pumpAt, false, now.AddMinutes(5), true, 90, false) == null, "Pump notice: once per late spell");
                    Check(alert.Check(now, 7, now.AddMinutes(-10), false, now, true, 90, false) == null && alert.Check(now.AddMinutes(100), 9, now.AddMinutes(-10), false, now.AddMinutes(100), true, 90, false) == 110,
                        "Pump notice: rearms after new pump data");
                    Check(new PumpAlert().Check(now, 2, pumpAt, false, now, true, 90, true) == 95, "Pump notice: overnight when chosen");
                    Check(new PumpAlert().Check(now, 12, now.AddMinutes(-121), true, now, true, 90, false) == 121 && new PumpAlert().Check(now, 12, null, false, now, true, 90, false) == null,
                        "Pump notice: approximate age at 120 minutes; unknown pump time never alerts");
                    string text = PumpAlert.Message(95, true);
                    Check(text.Contains("about 1 h 35 m") && !text.Contains("bolus") && !text.Contains("dose ") && !text.Contains("units"), "Pump notice text: age, no dosing advice");
                }
                reading.Time = now.AddMinutes(-10);
                Check(reading.IsStale(now, 10) && !reading.IsStale(now.AddSeconds(-1), 10), "Staleness boundary uses reading time");
                Check(OverlayWindow.Age(TimeSpan.FromSeconds(-1)) == "Clock ahead", "Future clock discrepancy made visible");
                var policy = new PollPolicy(); policy.Begin(now, 1);
                Check(!policy.CanPoll(now.AddSeconds(119)) && policy.CanPoll(now.AddSeconds(120)), "Minimum two-minute interval, including manual refresh");
                policy.Fail(401, now); Check(!policy.CanPoll(now.AddDays(1)), "Authentication failure suspends polling");
                policy = new PollPolicy(); policy.Fail(429, now);
                var midnight = new DateTimeOffset(2026, 10, 16, 0, 0, 5, TimeSpan.Zero);
                Check(policy.Next == midnight && !policy.CanPoll(midnight.AddSeconds(-1)), "429 pauses until next UTC day");
                Check(RateRecord.From(policy).ToPolicy().Next == midnight, "Daily rate pause can survive restart");
                policy = new PollPolicy(); policy.Fail(503, now); policy.Fail(503, now); Check(policy.Next == now.AddSeconds(240), "Transient failures use exponential backoff");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, now.AddSeconds(-30), 120);
                Check(policy.Next == now.AddSeconds(285), "On-time reading: next poll 5m15s after the reading");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, now.AddSeconds(-330), 120);
                Check(policy.Next == now.AddSeconds(120), "Late reading: retry at the 120 s floor");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, now.AddSeconds(-280), 300);
                Check(policy.Next == now.AddSeconds(300), "PollSeconds setting is never undercut");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, now.AddSeconds(90), 120);
                Check(policy.Next == now.AddSeconds(360), "Future-dated reading capped at 6 minutes");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, now.AddMinutes(-40), 120);
                Check(policy.Next == now.AddSeconds(300), "Signal loss falls back to 5 minutes");
                policy = new PollPolicy(); policy.Begin(now, 120); policy.Schedule(now, null, 120);
                Check(policy.Next == now.AddSeconds(300) && !policy.CanPoll(now.AddSeconds(299)), "No data falls back to 5 minutes");
                HttpTests(header).GetAwaiter().GetResult();
                ShareTests(now).GetAwaiter().GetResult();
                HistoryTests(now);
                DexcomApiTests().GetAwaiter().GetResult();
                using (var image = OverlayWindow.Draw(new Settings(), new DisplayState { Reading = reading }, now, 1))
                    Check(image.GetPixel(0, 0).A == 0 && image.GetPixel(170, 115).A > 0, "Per-pixel transparent corners and translucent panel");
                using (var image = OverlayWindow.Draw(new Settings { PanelOpacity = 0 }, new DisplayState(), now, 1))
                    Check(image.GetPixel(170, 115).A == 0, "Zero-opacity panel creates text-only overlay");
                using (var image = OverlayWindow.Draw(new Settings { PanelOpacity = 0, Locked = false }, new DisplayState(), now, 1))
                    Check(image.GetPixel(328, 184).A > 0 && image.GetPixel(170, 115).A == 0, "Move mode shows a clickable resize grip even at zero opacity");
                using (var image = OverlayWindow.Draw(new Settings { PanelOpacity = 0 }, new DisplayState(), now, 1))
                    Check(image.GetPixel(328, 184).A == 0, "Locked overlay has no resize grip");
                using (var image = OverlayWindow.Draw(new Settings(), new DisplayState { Reading = reading }, now, 1.5f))
                    Check(image.Width == 510 && image.HorizontalResolution == 96, "150% display scaling: text drawn at 96 DPI so fonts are not scaled twice");
                Check(OverlayWindow.ResizePercent(100, 340, 194, 0, 0) == 100 && OverlayWindow.ResizePercent(100, 340, 194, 340, 194) == 200
                    && OverlayWindow.ResizePercent(100, 340, 194, -170, -97) == 75 && OverlayWindow.ResizePercent(150, 510, 291, 51, 29) == 165
                    && OverlayWindow.ResizePercent(100, 340, 194, 1000, 1000) == 200, "Corner drag maps to Size % and stays within 75-200");
                MetricsChecks(now);
                results.Add("RESULT " + results.Count + " checks passed. Mocked API; no live account contacted.");
                File.WriteAllLines(Path.Combine(folder, "self-test.txt"), results); return 0;
            }
            catch (Exception ex) { results.Add("FAIL " + ex.GetType().Name + ": " + ex.Message); File.WriteAllLines(Path.Combine(folder, "self-test.txt"), results); return 1; }
        }
        private sealed class Stub : HttpMessageHandler
        {
            public Func<HttpRequestMessage, HttpResponseMessage> Respond;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { return Task.FromResult(Respond(request)); }
        }
        private static void HistoryTests(DateTimeOffset now)
        {
            string dir = Path.Combine(Path.GetTempPath(), "n8-history-" + Guid.NewGuid().ToString("N"));
            try
            {
                now = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
                Func<int, int, Reading> at = (minutesAgo, g) => new Reading { Time = now.AddMinutes(-minutesAgo), Mgdl = g };
                var h = new LocalHistory(dir);
                Check(h.ShareCount(now) == 288, "History: empty history asks Share for its full 24 hours");
                Check(h.Merge(new[] { at(10, 100), at(5, 105), at(0, 110) }, now) == 3 && h.ShareCount(now) == SensorQuality.ReadingsNeeded, "History: new readings kept; then the usual small Share read");
                Check(h.Merge(new[] { at(5, 105), new Reading { Time = now.AddSeconds(-10), Mgdl = 110 } }, now) == 0, "History: repeats within 30 seconds are not kept twice");
                Check(h.Merge(new[] { at(20, 90), at(15, 95) }, now) == 2, "History: older readings (backfill, import) are merged in order");
                Check(h.Merge(new[] { at(60 * 24 * 91, 80), at(1, 0), at(-10, 120) }, now) == 0, "History: over 90 days old, invalid or future readings are not kept");
                Check(h.ShareCount(now.AddHours(3)) == 38 && h.ShareCount(now.AddDays(3)) == 288, "History: a gap asks Share for just enough readings, at most 288");
                var again = new LocalHistory(dir);
                var kept = again.Since(DateTimeOffset.MinValue);
                Check(kept.Count == 5 && kept[0].Mgdl == 90 && kept[4].Mgdl == 110 && kept[4].Time == now && Math.Abs(again.Days(DateTimeOffset.MinValue) - 20.0 / 1440) < 1e-9, "History: reloads from disk in time order");
                string text = File.ReadAllText(again.FilePath);
                Check(text.StartsWith(LocalHistory.Header + "\r\n") && text.Split('\n').All(l => l.Length == 0 || l.TrimEnd('\r').Split(',').Length == 2), "History file holds only time and value");

                var eastern = TimeZoneInfo.CreateCustomTimeZone("Test Eastern", TimeSpan.FromHours(-5), "Test Eastern", "Test Eastern Standard", "Test Eastern Daylight",
                    new[] { TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2000, 1, 1), DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
                        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday)) });
                string csv = "Index,Timestamp (YYYY-MM-DDThh:mm:ss),Event Type,Event Subtype,Patient Info,Device Info,Source Device ID,Glucose Value (mg/dL),Insulin Value (u),Carb Value (grams),Duration (hh:mm:ss),Glucose Rate of Change (mg/dL/min),Transmitter Time (Long Integer),Transmitter ID\r\n" +
                    "1,,FirstName,,SECRETNAME,,,,,,,,,\r\n2,,DateOfBirth,,2019-01-01,,,,,,,,,\r\n3,,Device,,,\"Mobile App, G7\",iOS G7,,,,,,,\r\n" +
                    "4,2026-10-15T08:00:00,EGV,,,,iOS G7,123,,,,,1000,SERIAL1\r\n5,2026-12-15T08:00:00,EGV,,,,iOS G7,140,,,,,1300,SERIAL1\r\n" +
                    "6,2026-12-15T08:05:00,EGV,High,,,iOS G7,High,,,,,1600,SERIAL1\r\n7,2026-12-15T08:10:00,Calibration,,,,iOS G7,150,,,,,,SERIAL1\r\n";
                var parsed = ClarityImport.Parse(new StringReader("\uFEFF" + csv), eastern);
                Check(parsed.Readings.Count == 2 && parsed.Skipped == 1 && !parsed.Mmol, "Clarity: only numeric EGV rows read; High/Low, calibrations and header rows skipped");
                Check(parsed.Readings[0].Time == new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero) && parsed.Readings[1].Time == new DateTimeOffset(2026, 12, 15, 13, 0, 0, TimeSpan.Zero),
                    "Clarity: local times converted with daylight saving (UTC-4 in October, UTC-5 in December)");
                var mmol = ClarityImport.Parse(new StringReader("Index,Timestamp (YYYY-MM-DDThh:mm:ss),Event Type,Glucose Value (mmol/L)\r\n1,2026-12-15T08:00:00,EGV,6.7\r\n"), eastern);
                Check(mmol.Mmol && mmol.Readings.Count == 1 && mmol.Readings[0].Mgdl == 121, "Clarity: mmol/L exports converted to mg/dL");
                Reject(delegate { ClarityImport.Parse(new StringReader("a,b,c\r\n1,2,3\r\n"), eastern); }, "Clarity: other CSV files are refused");
                Check(ClarityImport.Split("1,\"a, \"\"b\"\"\",c").Count == 3 && ClarityImport.Split("1,\"a, \"\"b\"\"\",c")[1] == "a, \"b\"", "Clarity: quoted fields with commas");
                var keptSeries = Enumerable.Range(0, 100).Select(k => new Reading { Time = now.AddMinutes(-5 * k), Mgdl = 100 + (k * 7) % 50 }).OrderBy(r => r.Time).ToList();
                var shifted = keptSeries.Select(r => new Reading { Time = r.Time.AddHours(-3), Mgdl = r.Mgdl }).ToList();
                Check(ClarityImport.OffsetHours(shifted, keptSeries) == 3 && ClarityImport.OffsetHours(keptSeries.Select(r => new Reading { Time = r.Time, Mgdl = r.Mgdl }).ToList(), keptSeries) == 0 &&
                    ClarityImport.OffsetHours(shifted.Take(10).ToList(), keptSeries) == 0, "Clarity: an export from another time zone is lined up with kept readings, only with enough overlap");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }
        private static async Task ShareTests(DateTimeOffset now)
        {
            const string account = "11111111-2222-3333-4444-555555555555", session = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
            string login = Credentials.ShareCredential(" parent@example.com ", "pa:ss wörd");
            string u, p; Credentials.ShareLogin(login, out u, out p);
            Check(u == "parent@example.com" && p == "pa:ss wörd" && Credentials.Unprotect(Credentials.Protect(login)) == login, "Dexcom login: username trimmed, password kept exactly, DPAPI round trip");
            Reject(delegate { Credentials.ShareCredential("", "x"); }, "Dexcom login: username required");
            Reject(delegate { Credentials.ShareCredential("a", ""); }, "Dexcom login: password required");
            Check(Credentials.IsShare("dexcom-share:ous") && !Credentials.IsShare("dexcom-share:eu") && Credentials.ValidateSource("dexcom-share:us") == "dexcom-share:us" && Credentials.SourceName("dexcom-share:jp") == "Dexcom Share", "Share sources: us, ous, jp only");
            Reject(delegate { Credentials.ValidateSource("dexcom-share:https://evil.test"); }, "Share source cannot smuggle an address");
            Func<long, string> wt = ms => "Date(" + ms + ")";
            long t0 = now.ToUnixTimeMilliseconds();
            string readings = "[" + string.Join(",", Enumerable.Range(0, 12).Select(k => "{\"WT\":\"" + wt(t0 - 60000 - k * 300000L) + "\",\"ST\":\"x\",\"DT\":\"Date(" + (t0 - k * 300000L) + "-0500)\",\"Value\":" + (150 - 3 * k) + ",\"Trend\":\"FortyFiveUp\"}")) + "]";
            var calls = new List<string>();
            bool expire = false;
            int expectCount = SensorQuality.ReadingsNeeded;
            Func<HttpRequestMessage, HttpResponseMessage> respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri.StartsWith("https://shareous1.dexcom.com/ShareWebServices/Services/", StringComparison.Ordinal), "Share: HTTPS to the region's Share host only");
                string path = request.RequestUri.AbsolutePath, body = request.Content.ReadAsStringAsync().Result;
                calls.Add(path.Substring(path.LastIndexOf('/') + 1));
                Check(!Uri.UnescapeDataString(request.RequestUri.AbsoluteUri).Contains("wörd") && !request.RequestUri.AbsoluteUri.Contains("parent"), "Share: login never in the URL");
                if (path.EndsWith("AuthenticatePublisherAccount"))
                {
                    Check(body.Contains("\"accountName\":\"parent@example.com\"") && body.Contains("d89443d2-327c-4a6f-89e5-496bbb0317db"), "Share: account looked up by username with the outside-US application ID");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"" + account + "\"") };
                }
                if (path.EndsWith("LoginPublisherAccountById"))
                {
                    Check(body.Contains("\"accountId\":\"" + account + "\"") && !body.Contains("accountName"), "Share: sign-in by account ID");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"" + session + "\"") };
                }
                Check(path.EndsWith("Publisher/ReadPublisherLatestGlucoseValues") && request.RequestUri.Query == "?sessionId=" + session + "&minutes=1440&maxCount=" + expectCount, "Share: one read of the newest readings with the session");
                if (expire) { expire = false; return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"Code\":\"SessionIdNotFound\",\"Message\":\"x\"}") }; }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(readings) };
            };
            using (var client = new DexcomShareClient("ous", login, null, new Stub { Respond = respond }))
            {
                var r = await client.FetchAsync(CancellationToken.None);
                Check(r.Mgdl == 150 && r.Direction == "FortyFiveUp" && r.Time == DateTimeOffset.FromUnixTimeMilliseconds(t0 - 60000) && r.Delta == 3 && r.Forecast != null && r.Quality != null && !r.Quality.Flagged, "Share readings parsed (WT time, value, trend name) and analysed like Nightscout ones");
                Check(client.AccountId == account && string.Join(",", calls) == "AuthenticatePublisherAccount,LoginPublisherAccountById,ReadPublisherLatestGlucoseValues", "Share: first poll looks up the account ID, signs in, reads");
                Check(r.Recent != null && r.Recent.Count == 12 && r.Recent[0] == r, "Share: every returned reading is handed on for local history");
                expectCount = 288;
                var backfill = await client.FetchAsync(CancellationToken.None, 5000);
                Check(backfill.Mgdl == 150, "Share: a gap asks for up to 288 readings (24 hours), never more");
                expectCount = SensorQuality.ReadingsNeeded; calls.Clear();
                calls.Clear(); await client.FetchAsync(CancellationToken.None);
                Check(string.Join(",", calls) == "ReadPublisherLatestGlucoseValues", "Share: session reused, one request per poll");
                calls.Clear(); expire = true; await client.FetchAsync(CancellationToken.None);
                Check(string.Join(",", calls) == "ReadPublisherLatestGlucoseValues,LoginPublisherAccountById,ReadPublisherLatestGlucoseValues", "Share: expired session signs in again by ID and retries once");
            }
            calls.Clear();
            using (var client = new DexcomShareClient("ous", login, account.ToUpperInvariant(), new Stub { Respond = respond }))
            {
                await client.FetchAsync(CancellationToken.None);
                Check(string.Join(",", calls) == "LoginPublisherAccountById,ReadPublisherLatestGlucoseValues", "Share: a saved account ID skips the username lookup (works around refused lookups)");
            }
            Func<string, Stub> refusing = code => new Stub { Respond = delegate { return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"Code\":\"" + code + "\",\"Message\":\"no\"}") }; } };
            foreach (string code in new[] { "AccountPasswordInvalid", "SSO_AuthenticateMaxAttemptsExceeed", "ServiceUnavailable" })
            {
                ShareException caught = null;
                using (var client = new DexcomShareClient("us", login, null, refusing(code)))
                    try { await client.FetchAsync(CancellationToken.None); } catch (ShareException ex) { caught = ex; }
                Check(caught != null && caught.Code == code && caught.Auth == (code != "ServiceUnavailable") && caught.Locked == code.Contains("MaxAttempts"), "Share error " + code + " classified");
            }
            using (var client = new DexcomShareClient("us", login, null, new Stub { Respond = delegate { return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"00000000-0000-0000-0000-000000000000\"") }; } }))
            {
                bool refused = false;
                try { await client.FetchAsync(CancellationToken.None); } catch (ShareException ex) { refused = ex.Auth; }
                Check(refused && client.AccountId == null, "Share: the all-zero account ID counts as a refused sign-in");
            }
            Check(!new Settings { Server = "dexcom-share:us" }.ShowsInsulinRow() && new Settings { Server = "https://test.ns.gluroo.com" }.ShowsInsulinRow() && !new Settings { Server = "https://test.ns.gluroo.com", HideInsulin = true }.ShowsInsulinRow(), "Insulin row: optional, and never shown for Dexcom Share");
            var policy = new PollPolicy();
            int a = policy.AuthRefused(now), b = policy.AuthRefused(now), c = policy.AuthRefused(now);
            Check(a == 15 && b == 30 && c == 60 && !policy.Unauthorized && policy.Next == now.AddMinutes(60), "Refused sign-ins wait 15, 30, 60 minutes instead of giving up at once");
            Check(policy.AuthRefused(now) == 0 && policy.Unauthorized, "The fourth refusal in a row stops until the login is saved again");
            policy = new PollPolicy(); policy.AuthRefused(now); policy.Success();
            Check(policy.AuthFailures == 0 && RateRecord.From(new PollPolicy { AuthFailures = 2 }).ToPolicy().AuthFailures == 2, "A successful poll clears refusals; the count survives restart");
            Check(DexcomShareClient.Parse("[]", now) == null && DexcomShareClient.Parse("[{\"WT\":\"Date(" + t0 + ")\",\"Value\":120,\"Trend\":4}]", now).Direction == "Flat", "Share: empty list is no reading; numeric trend from older servers");
            Reject(delegate { DexcomShareClient.Parse("[{\"WT\":\"soon\",\"Value\":120}]", now); }, "Share: reading without a time rejected");
            Check(DexcomShareClient.Parse("[{\"WT\":\"Date(" + (t0 + 600000) + ")\",\"Value\":99},{\"WT\":\"Date(" + t0 + ")\",\"Value\":120}]", now).Mgdl == 120, "Share: future-dated reading skipped");
        }
        private static async Task DexcomApiTests()
        {
            const string redirect = "http://127.0.0.1:53682/callback";
            Check(DexcomApiClient.AuthorizeUrl("sandbox", "my id", redirect, "s1") == "https://sandbox-api.dexcom.com/v3/oauth2/login?client_id=my%20id&redirect_uri=http%3A%2F%2F127.0.0.1%3A53682%2Fcallback&response_type=code&scope=offline_access&state=s1"
                && DexcomApiClient.Host("eu") == "https://api.dexcom.eu" && DexcomApiClient.Host("jp") == "https://api.dexcom.jp" && DexcomApiClient.Host("us") == "https://api.dexcom.com", "Dexcom API: sign-in URL and regional hosts");
            foreach (string bad in new[] { "https://evil.test/callback", "http://127.0.0.1/callback", "http://127.0.0.1:53682/", "http://127.0.0.1:53682/cb?x=1", "http://192.168.1.5:53682/cb" })
                Reject(delegate { DexcomApiClient.ValidateRedirect(bad); }, "Dexcom API: redirect " + bad + " refused (loopback with port and path only)");
            string s1 = DexcomApiClient.NewState(), s2 = DexcomApiClient.NewState();
            Check(s1 != s2 && System.Text.RegularExpressions.Regex.IsMatch(s1, @"\A[A-Za-z0-9_-]{32}\z"), "Dexcom API: fresh URL-safe state per sign-in");
            var start = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            var windows = DexcomApiClient.Windows(start, start.AddDays(65));
            Check(windows.Count == 3 && windows[0].Key == start && windows[2].Value == start.AddDays(65) && windows.All(w => (w.Value - w.Key).TotalDays <= 30) && windows[1].Key == windows[0].Value, "Dexcom API: history split into windows of at most 30 days");
            Check(DexcomApiClient.EgvsPath(start, start.AddHours(1.5)) == "/v3/users/self/egvs?startDate=2026-11-01T00:00:00&endDate=2026-11-01T01:30:00", "Dexcom API: EGV query in UTC system time");
            var seen = new List<string>();
            var stub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                if (request.Method == HttpMethod.Post)
                {
                    string body = request.Content.ReadAsStringAsync().Result;
                    Check(request.RequestUri.AbsoluteUri == "https://sandbox-api.dexcom.com/v3/oauth2/token" && request.Content.Headers.ContentType.MediaType == "application/x-www-form-urlencoded" && request.RequestUri.Query.Length == 0, "Dexcom API: token request is a form POST; nothing in the URL");
                    seen.Add(body);
                    if (body.Contains("code=used")) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\",\"error_description\":\"code used was rejected\"}") };
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"AT1\",\"refresh_token\":\"RT2\",\"expires_in\":7200,\"token_type\":\"Bearer\"}") };
                }
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v3/users/self/egvs" && request.Headers.Authorization.Scheme == "Bearer" && request.Headers.Authorization.Parameter == "AT1" && !request.RequestUri.Query.Contains("AT1"), "Dexcom API: EGVs read with the bearer token, read-only GET");
                seen.Add(request.RequestUri.Query);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"recordType\":\"egv\",\"records\":[{\"systemTime\":\"2026-11-20T10:05:00\",\"displayTime\":\"2026-11-20T05:05:00\",\"value\":118,\"trend\":\"fortyFiveDown\",\"unit\":\"mg/dL\"},{\"systemTime\":\"2026-11-20T10:00:00\",\"value\":null,\"trend\":\"none\"},{\"systemTime\":\"2026-11-20T09:55:00\",\"value\":124,\"trend\":\"unknown\"}]}") };
            } };
            using (var client = new DexcomApiClient("sandbox", "cid", "top-secret", redirect, stub))
            {
                var t = await client.ExchangeAsync("abc", CancellationToken.None);
                Check(t.AccessToken == "AT1" && t.RefreshToken == "RT2" && t.ExpiresIn == 7200 && seen[0].Contains("grant_type=authorization_code") && seen[0].Contains("code=abc") && seen[0].Contains("client_secret=top-secret") && seen[0].Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A53682%2Fcallback"), "Dexcom API: code exchanged for tokens");
                await client.RefreshAsync("RT2", CancellationToken.None);
                Check(seen[1].Contains("grant_type=refresh_token") && seen[1].Contains("refresh_token=RT2") && !seen[1].Contains("code="), "Dexcom API: refresh form uses the refresh token");
                DexcomApiException caught = null;
                try { await client.ExchangeAsync("used", CancellationToken.None); } catch (DexcomApiException ex) { caught = ex; }
                Check(caught != null && caught.Error == "invalid_grant" && caught.StatusCode == 400 && !caught.Message.Contains("rejected"), "Dexcom API: OAuth error named, description not kept");
                seen.Clear();
                var list = await client.FetchEgvsAsync("AT1", start, start.AddDays(45), CancellationToken.None);
                Check(seen.Count == 2 && list.Count == 2 && list[0].Mgdl == 118 && list[0].Direction == "FortyFiveDown" && list[0].Time == new DateTimeOffset(2026, 11, 20, 10, 5, 0, TimeSpan.Zero) && list[1].Direction == null,
                    "Dexcom API: two windows, duplicates merged, null values skipped, systemTime read as UTC, trends mapped");
            }
            Reject(delegate { DexcomApiClient.ParseEgvs("[]"); }, "Dexcom API: unexpected EGV shape rejected");
            Reject(delegate { new DexcomApiClient("us", "cid", "", redirect).Dispose(); }, "Dexcom API: no client secret, no client");
            var q = DexcomApiClient.Query("?code=a%2Bb&state=x+y&code=second");
            Check(q["code"] == "a+b" && q["state"] == "x y", "Dexcom API: redirect query decoded, first value wins");
            int port;
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            var uri = new Uri("http://127.0.0.1:" + port + "/callback");
            var wait = DexcomApiClient.WaitForCodeAsync(uri, "st8", TimeSpan.FromSeconds(20));
            using (var browser = new HttpClient())
            {
                var miss = await browser.GetAsync("http://127.0.0.1:" + port + "/favicon.ico");
                var hit = await browser.GetAsync("http://127.0.0.1:" + port + "/callback?code=C0DE&state=st8");
                Check(miss.StatusCode == HttpStatusCode.NotFound && hit.IsSuccessStatusCode && await wait == "C0DE", "Dexcom API: loopback redirect returns the code; other paths ignored");
            }
            wait = DexcomApiClient.WaitForCodeAsync(uri, "st8", TimeSpan.FromSeconds(20));
            using (var browser = new HttpClient())
            {
                await browser.GetAsync("http://127.0.0.1:" + port + "/callback?code=C0DE&state=forged");
                bool refused = false;
                try { await wait; } catch (InvalidOperationException) { refused = true; }
                Check(refused, "Dexcom API: an answer with the wrong state is refused");
            }
        }
        private static async Task HttpTests(string header)
        {
            var stub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == "https://test.ns.gluroo.com/api/v1/entries.json?count=" + GlurooClient.FetchCount, "Read-only documented JSON endpoint");
                Check(string.Join("", request.Headers.GetValues("api-secret")) == header && !request.RequestUri.Query.Contains(header), "Credential sent only in api-secret header");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[{\"sgv\":123,\"dateString\":\"2026-10-15T00:00:00Z\",\"trend\":4}]") };
            } };
            using (var client = new GlurooClient(stub)) Check((await client.FetchAsync("https://test.ns.gluroo.com", header, CancellationToken.None)).Mgdl == 123, "HTTP parsing integration");
            var tokenStub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == "https://ns.example.org/cgm/api/v1/entries.json?count=" + GlurooClient.FetchCount && request.RequestUri.Query.IndexOf("readable", StringComparison.Ordinal) < 0, "Nightscout site under a path: same read-only endpoint, token not in the URL");
                Check(request.Headers.Authorization != null && request.Headers.Authorization.Scheme == "Bearer" && request.Headers.Authorization.Parameter == "readable-0123456789abcdef" && !request.Headers.Contains("api-secret"), "Access token sent as a bearer token, without an api-secret header");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[{\"sgv\":124,\"dateString\":\"2026-10-15T00:00:00Z\",\"trend\":4}]") };
            } };
            using (var client = new GlurooClient(tokenStub)) Check((await client.FetchAsync("https://ns.example.org/cgm", "token:readable-0123456789abcdef", CancellationToken.None)).Mgdl == 124, "Access-token request integration");
            var historyStub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/v1/entries.json" && Uri.UnescapeDataString(request.RequestUri.Query).Contains("find[date][$gte]=") && request.Content == null, "Fit history is one read-only GET of entries since a date");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            } };
            using (var client = new GlurooClient(historyStub)) Check(await client.FetchHistoryJsonAsync("https://test.ns.gluroo.com", header, DateTimeOffset.UtcNow.AddDays(-30), CancellationToken.None) == "[]", "Fit history request integration");
            Check(InsulinStatus.Parse("[{\"loop\":{\"iob\":{\"iob\":2.5}}}]", DateTimeOffset.UtcNow).Iob == 2.5 && InsulinStatus.Parse("[{\"openaps\":{\"iob\":[{\"iob\":0.75},{\"iob\":0.5}]}}]", DateTimeOffset.UtcNow).Iob == 0.75 &&
                InsulinStatus.Parse("[{\"openaps\":{\"iob\":{\"iob\":1.2}}}]", DateTimeOffset.UtcNow).Iob == 1.2 && InsulinStatus.Parse("[{\"uploader\":{\"battery\":50}}]", DateTimeOffset.UtcNow) == null, "IOB read from Loop, AndroidAPS/Trio and OpenAPS device status too");
            var treatmentsStub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == "https://test.ns.gluroo.com/api/v1/treatments.json?count=100" && request.Content == null, "Treatments check is a single read-only GET of the documented endpoint");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            } };
            using (var client = new GlurooClient(treatmentsStub)) Check(await client.FetchTreatmentsJsonAsync("https://test.ns.gluroo.com", header, CancellationToken.None) == "[]", "Treatments response returned for local summary");
            var iobStub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == "https://test.ns.gluroo.com/api/v1/devicestatus.json?count=1" && request.Content == null, "IOB is a single read-only GET of the documented devicestatus endpoint");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[{\"glurooIob\":0.4,\"glurooCob\":0}]") };
            } };
            using (var client = new GlurooClient(iobStub)) Check((await client.FetchIobAsync("https://test.ns.gluroo.com", header, CancellationToken.None)).Iob == 0.4, "IOB HTTP parsing integration");
            var pumpStub = new Stub { Respond = delegate(HttpRequestMessage request)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == "https://test.ns.gluroo.com/api/v1/treatments.json?count=5" && request.Content == null, "Pump-data fallback is a single small read-only GET of treatments");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[{\"eventType\":\"Temp Basal\",\"created_at\":\"2026-10-15T00:00:00Z\",\"enteredBy\":\"System\"}]") };
            } };
            using (var client = new GlurooClient(pumpStub)) Check((await client.FetchPumpDataTimeAsync("https://test.ns.gluroo.com", header, CancellationToken.None)) == new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero), "Pump-data fallback HTTP integration");
            foreach (int status in new[] { 401, 429, 302, 503 })
            {
                using (var client = new GlurooClient(new Stub { Respond = delegate { return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("not JSON") }; } }))
                {
                    bool failed = false;
                    try { await client.FetchAsync("https://test.ns.gluroo.com", header, CancellationToken.None); }
                    catch (ApiException ex) { failed = ex.StatusCode == status; }
                    Check(failed, "HTTP " + status + " handled before parsing error body");
                }
            }
            using (var client = new GlurooClient(new Stub { Respond = delegate { return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 65537)) }; } }))
            {
                bool failed = false;
                try { await client.FetchAsync("https://test.ns.gluroo.com", header, CancellationToken.None); } catch (FormatException) { failed = true; }
                Check(failed, "Oversized response rejected");
            }
        }
        /// <summary>Mock Control-IQ-like treatments: temp basals every 5 minutes, an automatic correction, a manual bolus. Newest 70 minutes old.</summary>
        internal static string SampleTreatments(DateTimeOffset now)
        {
            var parts = new List<string>();
            Func<int, string> at = delegate(int minutesAgo) { return now.AddMinutes(-minutesAgo).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture); };
            for (int i = 0; i < 12; i++)
                parts.Add("{\"eventType\":\"Temp Basal\",\"rate\":0.85,\"absolute\":0.85,\"duration\":5,\"created_at\":\"" + at(70 + i * 5) + "\",\"enteredBy\":\"Gluroo Tandem\"}");
            parts.Add("{\"eventType\":\"Correction Bolus\",\"insulin\":1.37,\"automatic\":true,\"notes\":\"Control-IQ technology automatic correction bolus\",\"created_at\":\"" + at(95) + "\",\"enteredBy\":\"Gluroo Tandem\"}");
            parts.Add("{\"eventType\":\"Meal Bolus\",\"insulin\":1.37,\"carbs\":30,\"notes\":\"private note\",\"created_at\":\"" + at(120) + "\",\"enteredBy\":\"Gluroo Tandem\"}");
            parts.Add("{\"eventType\":\"Bolus\",\"insulin\":0.85,\"created_at\":\"" + at(150) + "\",\"enteredBy\":\"parent@example.com via Tandem\"}");
            parts.Add("{\"eventType\":\"Note\",\"notes\":\"private note\",\"created_at\":\"" + at(160) + "\",\"enteredBy\":\"Tandem\"}");
            parts.Reverse();
            return "[" + string.Join(",", parts) + "]";
        }
        public static int Preview(string[] args)
        {
            string folder = Folder(args);
            var now = DateTimeOffset.UtcNow;
            string sampleReport = "SAMPLE FROM MOCKED DATA, NOT YOUR ACCOUNT" + Environment.NewLine + Environment.NewLine + TreatmentSummary.Parse(SampleTreatments(now), now).Report(now);
            File.WriteAllText(Path.Combine(folder, "treatments-check-sample.txt"), sampleReport, new UTF8Encoding(false));
            using (var form = new Form { Width = 720, Height = 640, FormBorderStyle = FormBorderStyle.FixedSingle, StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000), ShowInTaskbar = false })
            using (var box = new TextBox { Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 10f), Text = sampleReport.Replace("\r\n", "\n").Replace("\n", "\r\n"), BackColor = SystemColors.Window })
            {
                form.Controls.Add(box); form.CreateControl(); box.CreateControl();
                using (var bitmap = new Bitmap(box.Width, box.Height)) { box.DrawToBitmap(bitmap, new Rectangle(0, 0, box.Width, box.Height)); bitmap.Save(Path.Combine(folder, "treatments-check-sample.png"), ImageFormat.Png); }
            }
            var state = new DisplayState { Reading = new Reading { Mgdl = 112, Direction = "Flat", Time = now.AddMinutes(-2), Delta = -4, Forecast = 96, ForecastLow = 84, ForecastHigh = 108,
                Ahead = new double?[] { 108, 104, 100 }, AheadLow = new double?[] { 103, 96, 90 }, AheadHigh = new double?[] { 113, 112, 110 } }, Status = "Gluroo connected · click-through locked",
                Insulin = new InsulinStatus { Iob = 1.35, Fetched = now }, PumpData = now.AddMinutes(-23) };
            SaveImage(folder, "overlay-current.png", new Settings(), state, now);
            SaveImage(folder, "overlay-current-10m.png", new Settings { EstimateMinutes = 10 }, state, now);
            SaveImage(folder, "overlay-current-mmol-5m.png", new Settings { Mmol = true, EstimateMinutes = 5 }, state, now);
            SaveImage(folder, "overlay-current-mmol.png", new Settings { Mmol = true }, state, now);
            state.PumpData = now.AddMinutes(-88);
            SaveImage(folder, "overlay-pump-late.png", new Settings(), state, now);
            var keep = state.Reading;
            state.Reading = new Reading { Mgdl = 92, Direction = "FortyFiveDown", Time = now.AddMinutes(-1), Delta = -5, Forecast = 76, ForecastLow = 63, ForecastHigh = 89, LowInMinutes = 15 };
            SaveImage(folder, "overlay-low-notice.png", new Settings(), state, now);
            state.Reading = keep;
            state.PumpData = now.AddMinutes(-23);
            state.Reading.Time = now.AddMinutes(-17); state.Error = true; state.Status = "Connection unavailable · retry scheduled";
            SaveImage(folder, "overlay-stale.png", new Settings(), state, now);
            state.Demo = true; state.Error = false; state.Reading.Time = now.AddSeconds(-35); state.Status = "SIMULATED · no connection to Gluroo";
            SaveImage(folder, "overlay-demo.png", new Settings(), state, now);
            SaveImage(folder, "overlay-text-only.png", new Settings { PanelOpacity = 0 }, state, now);
            using (var icon = OverlayApp.MakeIcon()) using (var file = File.Create(Path.Combine(folder, "N8.ico"))) icon.Save(file);
            return 0;
        }
        private static void MetricsChecks(DateTimeOffset now)
        {
            var settings = new Settings();
            var state = new DisplayState { Reading = new Reading { Mgdl = 84, Direction = "SingleDown", Time = now.AddMinutes(-2), Delta = -9, Forecast = 62, ForecastLow = 50, ForecastHigh = 74, LowInMinutes = 15 },
                Insulin = new InsulinStatus { Iob = 1.25, Fetched = now }, PumpData = now.AddMinutes(-30) };
            string text = MetricsSnapshot.From(state, settings, now).Render(now, "1.3.0.0");
            Check(text.Contains("\nn8_glucose_mgdl 84\n") && text.Contains("n8_glucose_trend{direction=\"SingleDown\"} -2\n") && text.Contains("\nn8_glucose_delta_mgdl -9\n")
                && text.Contains("\nn8_estimate_20m_mgdl 62\n") && text.Contains("\nn8_estimate_20m_low_mgdl 50\n") && text.Contains("\nn8_estimate_20m_high_mgdl 74\n")
                && text.Contains("\nn8_iob_units 1.25\n") && text.Contains("\nn8_pump_data_age_seconds 1800\n") && text.Contains("\nn8_glucose_reading_age_seconds 120\n")
                && text.Contains("\nn8_low_notice 1\n") && text.Contains("\nn8_stale 0\n") && text.Contains("\nn8_offline 0\n"), "Metrics: current values in Prometheus text format");
            Check(!text.Contains("api-secret") && !text.Contains("Server") && text.Split('\n').All(l => l.Length == 0 || l.StartsWith("# ") || l.StartsWith("n8_")), "Metrics: only n8_ series, no connection details");
            string stale = MetricsSnapshot.From(state, settings, now.AddMinutes(30)).Render(now.AddMinutes(30), "x");
            Check(stale.Contains("\nn8_stale 1\n") && stale.Contains("\nn8_low_notice 0\n") && !stale.Contains("n8_estimate_20m_mgdl") && !stale.Contains("n8_glucose_delta_mgdl"), "Metrics: stale reading drops estimate, delta and notice");
            string demo = MetricsSnapshot.From(new DisplayState { Demo = true, Reading = state.Reading }, settings, now).Render(now, "x");
            Check(demo.Contains("\nn8_overlay_demo 1\n") && !demo.Contains("n8_glucose_mgdl"), "Metrics: simulated readings are never exported");
            bool rejected = true;
            foreach (var bad in new[] { "", "0.0.0.0", "192.168.0.0/24", "*", "prometheus.local" })
                try { MetricsExporter.ParseAllowList(bad); rejected = false; } catch (ArgumentException) { }
            Check(rejected && MetricsExporter.ParseAllowList("192.168.0.50").Count == 1, "Metrics: allow list takes single IP addresses only");
            using (var allowed = new MetricsExporter(0, new[] { IPAddress.Loopback }, "t", IPAddress.Loopback))
            using (var denied = new MetricsExporter(0, new[] { IPAddress.Parse("192.0.2.1") }, "t", IPAddress.Loopback))
            {
                allowed.Update(MetricsSnapshot.From(state, settings, DateTimeOffset.UtcNow));
                string ok = RawGet(allowed.Port, "/metrics"), missing = RawGet(allowed.Port, "/"), refused = RawGet(denied.Port, "/metrics");
                Check(ok.StartsWith("HTTP/1.1 200") && ok.Contains("text/plain; version=0.0.4") && ok.Contains("n8_glucose_mgdl 84"), "Metrics endpoint answers GET /metrics from an allowed address");
                Check(missing.StartsWith("HTTP/1.1 404") && !missing.Contains("n8_"), "Metrics endpoint serves nothing but /metrics");
                Thread.Sleep(200);
                Check(refused.Length == 0 && denied.Refused == 1, "Metrics endpoint sends nothing to an address not on the allow list");
            }
        }
        /// <summary>--ui-preview: draws the Settings connection tab (both sources) and each setup-wizard page to PNG files, off screen. No requests.</summary>
        public static int UiPreview(string[] args)
        {
            string folder = Folder(args);
            Func<Form, string, bool> snap = delegate(Form form, string name)
            {
                form.Refresh();
                using (var bitmap = new Bitmap(form.Width, form.Height)) { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size)); bitmap.Save(Path.Combine(folder, name), ImageFormat.Png); }
                return true;
            };
            using (var app = new OverlayApp(Path.Combine(folder, "ui-profile"), true, true))
            {
                using (var settings = new SettingsWindow(app) { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    settings.Show(); snap(settings, "ui-settings-nightscout.png");
                    foreach (Control parent in settings.Controls)
                    {
                        var tabs = parent as TabControl;
                        if (tabs == null) continue;
                        foreach (Control c in tabs.TabPages[0].Controls)
                        {
                            var box = c as ComboBox;
                            if (box != null && box.Items.Count == 4 && (string)box.Items[0] == "Gluroo or Nightscout") { box.SelectedIndex = 1; snap(settings, "ui-settings-share.png"); }
                        }
                    }
                }
                using (var wizard = new SetupWizard(app) { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    wizard.Show();
                    wizard.PreviewPage(0, false, null); snap(wizard, "ui-wizard-0.png");
                    wizard.PreviewPage(1, false, null); snap(wizard, "ui-wizard-1-gluroo.png");
                    wizard.PreviewPage(1, true, null); snap(wizard, "ui-wizard-1-share.png");
                    wizard.PreviewPage(2, true, null); snap(wizard, "ui-wizard-2.png");
                    wizard.PreviewPage(3, true, "Connected to Dexcom Share.\n\nNewest reading: 112 mg/dL →, 2m ago.\n\nCompare it with the CGM app. If it matches, press Finish."); snap(wizard, "ui-wizard-3.png");
                }
                app.ExitThread();
            }
            return 0;
        }
        private static string RawGet(int port, string path)
        {
            using (var client = new System.Net.Sockets.TcpClient())
            {
                client.Connect(IPAddress.Loopback, port);
                client.ReceiveTimeout = 5000;
                var stream = client.GetStream();
                var request = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: localhost\r\n\r\n");
                try { stream.Write(request, 0, request.Length); } catch (IOException) { }
                var memory = new MemoryStream(); var buffer = new byte[8192]; int n;
                try { while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) memory.Write(buffer, 0, n); }
                catch (IOException) { }
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }
        private static void SaveImage(string folder, string name, Settings settings, DisplayState state, DateTimeOffset now)
        {
            using (var bitmap = OverlayWindow.Draw(settings, state, now, 1)) bitmap.Save(Path.Combine(folder, name), ImageFormat.Png);
        }
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Native.Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        public static int Smoke(string[] args)
        {
            string folder = Folder(args);
            int result = 0;
            using (var app = new OverlayApp(Path.Combine(folder, "smoke-profile"), true, true))
            using (var behind = new Form { Text = "N8 verification surface", TopMost = true, StartPosition = FormStartPosition.Manual, Location = new Point(10, 10), Size = new Size(700, 400) })
            using (var timer = new System.Windows.Forms.Timer { Interval = 1500 })
            {
                behind.Show(); behind.Activate();
                timer.Tick += delegate
                {
                    timer.Stop();
                    try
                    {
                        app.Config.X = 40; app.Config.Y = 60; app.Config.Locked = true; app.Overlay.Apply(app.Config);
                        app.Overlay.KeepOnTop();
                        int style = Native.GetWindowLong(app.Overlay.Handle, -20);
                        Check((style & Native.Layered) != 0 && (style & Native.Transparent) != 0 && (style & Native.NoActivate) != 0 && (style & 8) != 0, "Native layered, click-through, no-activate, topmost styles");
                        var point = new Native.Point(app.Overlay.Left + 100, app.Overlay.Top + 70);
                        IntPtr underlying = GetAncestor(WindowFromPoint(point), 2);
                        Check(underlying != IntPtr.Zero && underlying != app.Overlay.Handle, "Locked overlay passes hit testing to underlying window");
                        results.Add("INFO Hotkeys available: " + app.Overlay.HotkeysAvailable + "; registration errors: " + app.Overlay.LockHotkeyError + ", " + app.Overlay.VisibilityHotkeyError);
                        IntPtr foreground = GetForegroundWindow(); app.Overlay.Hide(); app.Overlay.Show(); app.Overlay.Render();
                        Check(GetForegroundWindow() == foreground, "Showing overlay does not steal keyboard focus");
                        app.Config.Locked = false; app.Overlay.Apply(app.Config);
                        Check(GetAncestor(WindowFromPoint(point), 2) == app.Overlay.Handle, "Move mode receives mouse hit testing");
                        app.Config.X = 99999; app.Config.Y = -99999; app.Overlay.Apply(app.Config);
                        Check(Screen.FromRectangle(app.Overlay.Bounds).WorkingArea.Contains(app.Overlay.Bounds), "Offscreen position recovered to connected monitor");
                        app.Config.Locked = true; app.Overlay.Apply(app.Config);
                        using (var settings = new SettingsWindow(app))
                        {
                            settings.Show(); settings.Refresh();
                            Button saveButton = null;
                            foreach (Control parent in settings.Controls)
                                foreach (Control child in parent.Controls)
                                    if (child is Button && child.Text == "Save & connect") saveButton = (Button)child;
                            Check(saveButton != null && saveButton.Visible && saveButton.Parent.ClientRectangle.Contains(saveButton.Bounds), "Save button visible and inside settings footer");
                            foreach (Control control in settings.Controls)
                            {
                                var tabs = control as TabControl;
                                if (tabs == null) continue;
                                for (int tab = 0; tab < tabs.TabCount; tab++)
                                {
                                    tabs.SelectedIndex = tab; settings.Refresh();
                                    using (var bitmap = new Bitmap(settings.Width, settings.Height)) { settings.DrawToBitmap(bitmap, new Rectangle(Point.Empty, settings.Size)); bitmap.Save(Path.Combine(folder, "settings-" + tab + ".png")); }
                                    if (tab == 0) foreach (Control c in tabs.TabPages[0].Controls)
                                    {
                                        var box = c as ComboBox;
                                        if (box == null || box.Items.Count != 4 || (string)box.Items[0] != "Gluroo or Nightscout") continue;
                                        box.SelectedIndex = 1; settings.Refresh();
                                        using (var bitmap = new Bitmap(settings.Width, settings.Height)) { settings.DrawToBitmap(bitmap, new Rectangle(Point.Empty, settings.Size)); bitmap.Save(Path.Combine(folder, "settings-0-share.png")); }
                                        box.SelectedIndex = 0; settings.Refresh();
                                    }
                                }
                            }
                            saveButton.PerformClick();
                            Check(File.Exists(Path.Combine(folder, "smoke-profile", "settings.json")), "Settings Save action persists through the actual UI");
                            settings.Close();
                        }
                        string authRoot = Path.Combine(folder, "auth-recovery-profile");
                        var authSettings = new Settings { Server = "https://test.ns.gluroo.com", ProtectedCredential = Credentials.Protect(Credentials.Header("old-test-token", false)) };
                        new SettingsStore(authRoot).Save(authSettings);
                        var paused = new PollPolicy { Unauthorized = true, Next = DateTimeOffset.UtcNow.AddMinutes(2), LastAttempt = DateTimeOffset.UtcNow };
                        File.WriteAllText(Path.Combine(authRoot, "request-limits.json"), new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new Dictionary<string, RateRecord> { { authSettings.Server, RateRecord.From(paused) } }));
                        using (var recovery = new OverlayApp(authRoot, true, true))
                        {
                            var corrected = recovery.Config.Copy(); corrected.ProtectedCredential = Credentials.Protect(Credentials.Header("new-test-token", false));
                            recovery.ApplySettings(corrected, true);
                            var savedRates = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, RateRecord>>(File.ReadAllText(Path.Combine(authRoot, "request-limits.json")));
                            Check(!savedRates[authSettings.Server].Unauthorized && savedRates[authSettings.Server].NextTicks == paused.Next.UtcTicks, "Changed credential persists authorization reset before next request without bypassing cooldown");
                            recovery.ExitThread();
                        }
                        results.Add("RESULT Native UI smoke checks passed. Demo mode; no live account contacted.");
                    }
                    catch (Exception ex) { results.Add("FAIL " + ex.GetType().Name + ": " + ex.Message); result = 1; }
                    finally { File.WriteAllLines(Path.Combine(folder, "smoke-test.txt"), results); behind.Close(); app.ExitThread(); }
                };
                timer.Start(); Application.Run(app);
            }
            return result;
        }
    }
}
