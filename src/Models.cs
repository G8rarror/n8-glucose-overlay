using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace N8
{
    public sealed class Settings
    {
        public string Server { get; set; }
        public string ProtectedCredential { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int ScalePercent { get; set; }
        public int PanelOpacity { get; set; }
        public int StaleMinutes { get; set; }
        public int PollSeconds { get; set; }
        public bool Mmol { get; set; }
        public bool Locked { get; set; }
        /// <summary>Serve GET /metrics for Prometheus. Off by default.</summary>
        public bool MetricsEnabled { get; set; }
        public int MetricsPort { get; set; }
        /// <summary>Comma-separated IP addresses allowed to read /metrics (the Prometheus server).</summary>
        public string MetricsAllowFrom { get; set; }
        /// <summary>Refit the 20-minute estimate on ModelFitter.RefitDue's schedule and switch only when the new fit passes every check. On for new installs since 1.7.0; settings saved earlier keep their choice.</summary>
        public bool AutoRefit { get; set; }
        /// <summary>Which estimate the overlay shows: 5, 10, 15 or 20 minutes ahead. Default 20.</summary>
        public int EstimateMinutes { get; set; }
        public static readonly int[] EstimateChoices = { 5, 10, 15, 20 };
        /// <summary>Dexcom Share account ID saved after the first successful sign-in, so later sign-ins go by ID (see DexcomShareClient). Not a secret on its own; cleared when the login changes.</summary>
        public string ShareAccountId { get; set; }
        /// <summary>Hide the insulin row (IOB and pump-data age). Off by default; the row is always hidden for Dexcom Share, which has no insulin data.</summary>
        public bool HideInsulin { get; set; }
        public bool ShowsInsulinRow() { return !HideInsulin && !Credentials.IsShare(Server); }
        /// <summary>Minutes without new pump data before the "pump data late" tray notice (see PumpAlert); -1 is off, 0 (settings saved before 1.8.0) means the default.</summary>
        public int PumpAlertMinutes { get; set; }
        public static readonly int[] PumpAlertChoices = { 90, 120, 180 };
        /// <summary>Also show the pump-data notice between 22:00 and 07:00. Off by default: overnight it waits until 07:00.</summary>
        public bool PumpAlertAtNight { get; set; }
        public Settings()
        {
            X = 40; Y = 40; ScalePercent = 100; PanelOpacity = 78;
            StaleMinutes = 10; PollSeconds = 120; Locked = true; MetricsPort = 9102; EstimateMinutes = 20; AutoRefit = true; PumpAlertMinutes = PumpAlert.DefaultMinutes;
        }
        public void Validate()
        {
            // Settings saved before 1.5.0 have no EstimateMinutes (0); anything unexpected falls back to 20.
            if (Array.IndexOf(EstimateChoices, EstimateMinutes) < 0) EstimateMinutes = Reading.ForecastMinutes;
            if (PumpAlertMinutes != -1 && Array.IndexOf(PumpAlertChoices, PumpAlertMinutes) < 0) PumpAlertMinutes = PumpAlert.DefaultMinutes;
            ScalePercent = Math.Max(75, Math.Min(200, ScalePercent));
            PanelOpacity = Math.Max(0, Math.Min(95, PanelOpacity));
            StaleMinutes = Math.Max(5, Math.Min(30, StaleMinutes));
            PollSeconds = Math.Max(120, Math.Min(900, PollSeconds));
            if (MetricsPort < 1024 || MetricsPort > 65535) MetricsPort = 9102;
        }
        public Settings Copy() { return (Settings)MemberwiseClone(); }
    }

    public static class Credentials
    {
        /// <summary>
        /// Any HTTPS Nightscout site: Gluroo (https://your-id.ns.gluroo.com) or a self-run or hosted Nightscout, optionally on
        /// another port or under a path (reverse proxy). Never plain HTTP, user info, a query, a fragment, or an API path,
        /// so a credential cannot be pasted into the address. Returns scheme://host[:port][/path] without a trailing slash.
        /// </summary>
        public static string ValidateServer(string text)
        {
            Uri uri;
            if (text == null || text.IndexOf('%') >= 0 || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                !Regex.IsMatch(uri.AbsolutePath, @"\A(/[A-Za-z0-9._~-]+)*/?\z") ||
                Regex.IsMatch(uri.AbsolutePath, @"(\A|/)api(/|\z)", RegexOptions.IgnoreCase))
                throw new ArgumentException("Enter the HTTPS base address of your Nightscout site, such as https://your-id.ns.gluroo.com or https://yoursite.example.com. Do not include a token, API path, or query.");
            return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + uri.AbsolutePath.TrimEnd('/');
        }
        /// <summary>True for Gluroo's own Nightscout-compatible addresses.</summary>
        public static bool IsGluroo(string server)
        {
            Uri uri;
            return !string.IsNullOrEmpty(server) && Uri.TryCreate(server, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.IsDefaultPort && uri.AbsolutePath == "/" &&
                Regex.IsMatch(uri.DnsSafeHost, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.ns\.gluroo\.com\z", RegexOptions.IgnoreCase);
        }
        /// <summary>"Gluroo", "Nightscout" or "Dexcom Share", for status text.</summary>
        public static string SourceName(string server) { return IsShare(server) ? "Dexcom Share" : IsGluroo(server) ? "Gluroo" : "Nightscout"; }
        /// <summary>Dexcom Share sources are stored as "dexcom-share:us", "dexcom-share:ous" or "dexcom-share:jp" in Settings.Server.</summary>
        public const string SharePrefix = "dexcom-share:";
        public static readonly string[] ShareRegions = { "us", "ous", "jp" };
        public static bool IsShare(string server) { return server != null && server.StartsWith(SharePrefix, StringComparison.Ordinal) && Array.IndexOf(ShareRegions, server.Substring(SharePrefix.Length)) >= 0; }
        public static string ShareRegion(string server) { return IsShare(server) ? server.Substring(SharePrefix.Length) : null; }
        /// <summary>A Nightscout address (see ValidateServer) or a Dexcom Share region source.</summary>
        public static string ValidateSource(string text) { return IsShare(text) ? text : ValidateServer(text); }
        /// <summary>Marks a stored Dexcom Share login: "share:" + base64(username) + ":" + base64(password), kept only DPAPI-encrypted.</summary>
        public const string SharePrefixCredential = "share:";
        public static bool IsShareCredential(string credential) { return credential != null && credential.StartsWith(SharePrefixCredential, StringComparison.Ordinal); }
        /// <summary>The Dexcom account that shares (not a follower's): username, email or phone number, and its password.</summary>
        public static string ShareCredential(string username, string password)
        {
            username = (username ?? "").Trim();
            if (username.Length < 1 || username.Length > 254 || username.Any(char.IsControl)) throw new ArgumentException("Enter the Dexcom username, email or phone number of the account that shares (not a follower's).");
            if (string.IsNullOrEmpty(password) || password.Length > 256 || password.Any(char.IsControl)) throw new ArgumentException("Enter the Dexcom password.");
            return SharePrefixCredential + Convert.ToBase64String(Encoding.UTF8.GetBytes(username)) + ":" + Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
        }
        /// <summary>Splits a stored Share credential; throws ArgumentException when it is malformed.</summary>
        public static void ShareLogin(string credential, out string username, out string password)
        {
            username = password = null;
            string[] parts = IsShareCredential(credential) ? credential.Substring(SharePrefixCredential.Length).Split(':') : new string[0];
            try { if (parts.Length == 2) { username = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0])); password = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])); } }
            catch (FormatException) { }
            if (username == null) throw new ArgumentException("The saved Dexcom login is unreadable. Enter it again.");
            ShareCredential(username, password);
        }
        /// <summary>Marks a stored Nightscout access token (sent as a bearer token) rather than an api-secret header.</summary>
        public const string TokenPrefix = "token:";
        public static string Header(string input, bool alreadyHashed)
        {
            input = input.Trim();
            if (alreadyHashed)
            {
                if (!Regex.IsMatch(input, @"\A[0-9a-fA-F]{40}\z")) throw new ArgumentException("The API Secret Header must contain exactly 40 hexadecimal characters.");
                return input.ToLowerInvariant();
            }
            if (input.Length < 1 || input.Length > 512 || input.Any(char.IsControl)) throw new ArgumentException("Enter the API secret.");
            using (var hash = SHA1.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(input))).Replace("-", "").ToLowerInvariant();
        }
        /// <summary>A Nightscout access token from Admin Tools (for example readable-0123456789abcdef); read-only when its role is "readable".</summary>
        public static string AccessToken(string input)
        {
            input = (input ?? "").Trim();
            if (input.StartsWith(TokenPrefix, StringComparison.Ordinal)) input = input.Substring(TokenPrefix.Length);
            if (!Regex.IsMatch(input, @"\A[A-Za-z0-9._~-]{4,256}\z")) throw new ArgumentException("Enter the access token exactly as Nightscout's Admin Tools shows it, such as readable-0123456789abcdef.");
            return TokenPrefix + input;
        }
        public static bool IsToken(string credential) { return credential != null && credential.StartsWith(TokenPrefix, StringComparison.Ordinal); }
        /// <summary>Checks a stored credential: a 40-character api-secret header, or a prefixed access token.</summary>
        public static string Credential(string stored)
        {
            if (IsShareCredential(stored)) { string u, p; ShareLogin(stored, out u, out p); return stored; }
            return IsToken(stored) ? AccessToken(stored) : Header(stored, true);
        }
        public static string Protect(string header)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(header), null, DataProtectionScope.CurrentUser));
        }
        public static string Unprotect(string value)
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
            try { return Credential(Encoding.UTF8.GetString(bytes)); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
    }

    public sealed class SettingsStore
    {
        public readonly string FilePath;
        public SettingsStore(string root) { FilePath = Path.Combine(root, "settings.json"); }
        public Settings Load()
        {
            if (!File.Exists(FilePath)) return new Settings();
            var settings = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath));
            if (settings == null) throw new InvalidDataException("Settings are empty.");
            settings.Validate();
            return settings;
        }
        public void Save(Settings settings)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(settings), new UTF8Encoding(false));
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
            else File.Move(temporary, FilePath);
        }
    }

    public sealed class Reading
    {
        public int Mgdl;
        public DateTimeOffset Time;
        public string Direction;
        /// <summary>Change since the previous reading, normalized to mg/dL per 5 minutes. Null without a usable previous reading.</summary>
        public double? Delta;
        /// <summary>Projected mg/dL ForecastMinutes after this reading, from the damped trend (TrendModel). Null when history is too short, gapped, or noisy.</summary>
        public double? Forecast;
        /// <summary>80% range around Forecast.</summary>
        public double? ForecastLow, ForecastHigh;
        /// <summary>The older straight-line projection, kept for comparison in the forecast log; not shown.</summary>
        public double? LinearForecast;
        /// <summary>Filtered rate of change, mg/dL per minute.</summary>
        public double? Rate;
        /// <summary>Recent readings jump around too much for a trend estimate.</summary>
        public bool Noisy;
        /// <summary>Minutes until a low (lower edge of range) or high (estimate) threshold may be crossed, within TrendModel.ThresholdHorizon.</summary>
        public int? LowInMinutes, HighInMinutes;
        /// <summary>CGM is low or near low and still falling: the real level may already be lower (sensor lag).</summary>
        public bool LowNow;
        /// <summary>When this PC first received the reading (UTC); null for readings that did not come from a live poll.</summary>
        public DateTimeOffset? Seen;
        /// <summary>Shorter-horizon estimates, one per entry of ShortHorizons, with their 80% ranges. Null when there is no estimate.</summary>
        public double?[] Ahead, AheadLow, AheadHigh;
        /// <summary>Sensor-quality check of this reading against those before it; when flagged the estimate text is paused (notices are unaffected).</summary>
        public SensorQuality.Result Quality;
        /// <summary>Every reading the poll returned (newest first, deduplicated, this one included), for LocalHistory; null for readings not from a poll.</summary>
        public List<Reading> Recent;
        public static readonly int[] ShortHorizons = { 5, 10, 15 };
        public const int ForecastMinutes = 20;
        public string Arrow { get { return TrendArrow(Direction); } }
        public static string TrendArrow(string direction)
        {
            switch (direction)
            {
                case "DoubleUp": return "↑↑";
                case "SingleUp": return "↑";
                case "FortyFiveUp": return "↗";
                case "Flat": return "→";
                case "FortyFiveDown": return "↘";
                case "SingleDown": return "↓";
                case "DoubleDown": return "↓↓";
                default: return "?";
            }
        }
        public bool IsStale(DateTimeOffset now, int minutes) { return now - Time >= TimeSpan.FromMinutes(minutes); }
        public string Value(bool mmol) { return mmol ? (Mgdl / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) : Mgdl.ToString(CultureInfo.InvariantCulture); }
        public string DeltaText(bool mmol)
        {
            if (Delta == null) return null;
            double d = mmol ? Delta.Value / 18.0182 : Delta.Value;
            string text = mmol ? d.ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(d, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            if (text == "-0" || text == "-0.0") text = text.Substring(1);
            return (text.StartsWith("-") ? "" : "+") + text;
        }
        public string ForecastText(bool mmol) { return ValueText(Forecast, mmol); }
        private static string ValueText(double? value, bool mmol)
        {
            if (value == null) return null;
            double f = value.Value;
            // CGM range is 40-400 mg/dL; never imply precision outside it.
            if (f < 40) return mmol ? "<2.2" : "<40";
            if (f > 400) return mmol ? ">22.2" : ">400";
            return mmol ? (f / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(f).ToString("0", CultureInfo.InvariantCulture);
        }
        /// <summary>The estimate and its 80% range the given minutes ahead (5, 10, 15 or 20); false when there is none.</summary>
        public bool EstimateAt(int minutes, out double? middle, out double? low, out double? high)
        {
            middle = low = high = null;
            if (minutes == ForecastMinutes) { middle = Forecast; low = ForecastLow; high = ForecastHigh; }
            else
            {
                int i = Array.IndexOf(ShortHorizons, minutes);
                if (i < 0) return false;
                if (Ahead != null && i < Ahead.Length) middle = Ahead[i];
                if (AheadLow != null && i < AheadLow.Length) low = AheadLow[i];
                if (AheadHigh != null && i < AheadHigh.Length) high = AheadHigh[i];
            }
            return middle != null && low != null && high != null;
        }
        /// <summary>"est. ~178 (150–205) in 20m": the middle estimate first, then its range. Null when there is no estimate.</summary>
        public string EstimateText(bool mmol) { return EstimateText(mmol, ForecastMinutes); }
        /// <summary>The estimate text for the chosen horizon, labelled with it ("in 10m").</summary>
        public string EstimateText(bool mmol, int minutes)
        {
            double? m, lo, hi;
            if (Quality != null && Quality.Flagged) return Quality.Text(mmol);
            if (!EstimateAt(minutes, out m, out lo, out hi)) return Noisy ? "est. — noisy readings" : null;
            string middle = ValueText(m, mmol), tail = " in " + minutes + "m";
            // Outside the CGM's 40-400 range the middle is already "<40" or ">400"; a range adds nothing.
            if (middle.StartsWith("<") || middle.StartsWith(">")) return "est. " + middle + tail;
            return "est. ~" + middle + " (" + RangeText(lo, hi, mmol) + ")" + tail;
        }
        /// <summary>"150–175", clamped to the 40-400 CGM range. Null without a range.</summary>
        public string RangeText(bool mmol) { return RangeText(ForecastLow, ForecastHigh, mmol); }
        private static string RangeText(double? low, double? high, bool mmol)
        {
            if (low == null || high == null) return null;
            double lo = low.Value, hi = high.Value;
            if (hi < 40) return mmol ? "<2.2" : "<40";
            if (lo > 400) return mmol ? ">22.2" : ">400";
            Func<double, string> f = x => mmol ? (x / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(x).ToString("0", CultureInfo.InvariantCulture);
            return (lo < 40 ? "<" + f(40) : f(lo)) + "–" + (hi > 400 ? ">" + f(400) : f(hi));
        }
        /// <summary>Threshold notice for the status line, or null.</summary>
        public string ThresholdText(bool mmol)
        {
            Func<int, string> f = x => mmol ? (x / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) : x.ToString(CultureInfo.InvariantCulture);
            if (LowNow) return "Low possible now · check finger stick";
            if (LowInMinutes != null) return "Heading below " + f(TrendModel.LowThreshold) + " in ~" + LowInMinutes + "m · estimate";
            if (HighInMinutes != null) return "Above " + f(TrendModel.HighThreshold) + " likely in ~" + HighInMinutes + "m · estimate";
            return null;
        }
        /// <summary>Runs the analysis on readings already in memory (newest first, deduplicated). Used by the backtest.</summary>
        public static Reading AnalyzeNewest(List<Reading> readings, TrendModel.Options options)
        {
            Analyze(readings, options);
            return readings[0];
        }
        /// <summary>Fills Delta and Forecast on readings[0] (newest first, deduplicated).</summary>
        private static void Analyze(List<Reading> readings, TrendModel.Options options = null)
        {
            var newest = readings[0];
            newest.Quality = SensorQuality.Assess(readings);
            if (readings.Count >= 2)
            {
                double gap = (newest.Time - readings[1].Time).TotalMinutes;
                if (gap >= 2.5 && gap <= 10) newest.Delta = (newest.Mgdl - readings[1].Mgdl) * 5.0 / gap;
            }
            // Damped trend over contiguous readings in the last 30 minutes (what is fetched).
            var trend = Window(readings, 30.5);
            if (trend != null) TrendModel.Apply(trend, options);
            // Straight line over the last 20 minutes, kept for comparison.
            var window = Window(readings, 20.5);
            if (window == null) return;
            // Least-squares line, x in minutes relative to the newest reading.
            int n = window.Count;
            double sx = 0, sy = 0, sxx = 0, sxy = 0;
            foreach (var r in window)
            {
                double x = (r.Time - newest.Time).TotalMinutes;
                sx += x; sy += r.Mgdl; sxx += x * x; sxy += x * r.Mgdl;
            }
            double denominator = n * sxx - sx * sx;
            if (denominator <= 0) return;
            double slope = (n * sxy - sx * sy) / denominator, intercept = (sy - slope * sx) / n;
            double squares = 0;
            foreach (var r in window)
            {
                double residual = r.Mgdl - (intercept + slope * (r.Time - newest.Time).TotalMinutes);
                squares += residual * residual;
            }
            // A noisy or curving trace makes a straight-line projection misleading, so show nothing.
            if (Math.Sqrt(squares / n) > 6) return;
            newest.LinearForecast = intercept + slope * ForecastMinutes;
        }
        /// <summary>Contiguous readings (gaps of at most 7.5 minutes) within the given minutes of the newest; null if fewer than 3 or spanning under 9.5 minutes.</summary>
        internal static List<Reading> Window(List<Reading> readings, double minutes)
        {
            var newest = readings[0];
            var window = new List<Reading> { newest };
            for (int i = 1; i < readings.Count; i++)
            {
                if ((window[window.Count - 1].Time - readings[i].Time).TotalMinutes > 7.5) break;
                if ((newest.Time - readings[i].Time).TotalMinutes > minutes) break;
                window.Add(readings[i]);
            }
            return window.Count < 3 || (newest.Time - window[window.Count - 1].Time).TotalMinutes < 9.5 ? null : window;
        }
        public static Reading Parse(string json, DateTimeOffset now)
        {
            object parsed;
            try { parsed = new JavaScriptSerializer { MaxJsonLength = 65536 }.DeserializeObject(json); }
            catch (ArgumentException) { throw new FormatException("Invalid JSON response."); }
            var array = parsed as object[];
            if (array == null) throw new FormatException("Expected a JSON array.");
            var readings = new List<Reading>();
            foreach (var item in array)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null || (entry.ContainsKey("type") && Convert.ToString(entry["type"]) != "sgv")) continue;
                int sgv;
                if (!entry.ContainsKey("sgv") || !int.TryParse(Convert.ToString(entry["sgv"], CultureInfo.InvariantCulture), out sgv) || sgv < 1 || sgv > 1000) continue;
                DateTimeOffset time;
                if (!TryTime(entry, out time) || time > now.AddMinutes(2)) continue;
                string direction = entry.ContainsKey("direction") ? Convert.ToString(entry["direction"]) : null;
                if (string.IsNullOrWhiteSpace(direction))
                {
                    int trend;
                    if (entry.ContainsKey("trend") && int.TryParse(Convert.ToString(entry["trend"]), out trend))
                    {
                        string[] names = { "None", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown", "NotComputable", "OutOfRange" };
                        if (trend >= 0 && trend < names.Length) direction = names[trend];
                    }
                }
                readings.Add(new Reading { Mgdl = sgv, Time = time, Direction = direction });
            }
            if (array.Length > 0 && readings.Count == 0) throw new FormatException("No valid CGM entry or timestamp.");
            if (readings.Count == 0) return null;
            // Newest first; drop duplicate uploads of the same sensor reading (within 30 seconds).
            var ordered = new List<Reading>();
            foreach (var r in readings.OrderByDescending(r => r.Time))
                if (ordered.Count == 0 || (ordered[ordered.Count - 1].Time - r.Time).TotalSeconds >= 30) ordered.Add(r);
            Analyze(ordered);
            ordered[0].Recent = ordered;
            return ordered[0];
        }
        /// <summary>Every valid reading in a Nightscout entries array, newest first and deduplicated; nothing analysed. Used by the backtest.</summary>
        public static List<Reading> ParseAll(string json, DateTimeOffset now)
        {
            var all = new List<Reading>();
            object parsed = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 }.DeserializeObject(json);
            var array = parsed as object[];
            if (array == null) throw new FormatException("Expected a JSON array.");
            foreach (var item in array)
            {
                Reading single;
                // Nightscout history can hold meter readings, calibrations and other non-CGM entries; skip them.
                try { single = Parse(new JavaScriptSerializer { MaxJsonLength = 65536 }.Serialize(new[] { item }), now); }
                catch (FormatException) { continue; }
                if (single != null) all.Add(new Reading { Mgdl = single.Mgdl, Time = single.Time, Direction = single.Direction });
            }
            var ordered = new List<Reading>();
            foreach (var r in all.OrderByDescending(r => r.Time))
                if (ordered.Count == 0 || (ordered[ordered.Count - 1].Time - r.Time).TotalSeconds >= 30) ordered.Add(r);
            return ordered;
        }
        private static bool TryTime(Dictionary<string, object> entry, out DateTimeOffset time)
        {
            time = default(DateTimeOffset);
            foreach (string key in new[] { "date", "mills" })
            {
                long ms;
                if (entry.ContainsKey(key) && long.TryParse(Convert.ToString(entry[key], CultureInfo.InvariantCulture), out ms))
                {
                    try { time = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(ms); return ms > 0; }
                    catch (ArgumentOutOfRangeException) { }
                }
            }
            foreach (string key in new[] { "dateString", "sysTime" })
                if (entry.ContainsKey(key) && DateTimeOffset.TryParse(Convert.ToString(entry[key]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time)) return true;
            return false;
        }
    }

    public sealed class DisplayState
    {
        public Reading Reading;
        public string Status = "Set up the connection from the tray";
        public bool Error;
        public bool Demo;
        /// <summary>Insulin on board from the site; null until fetched. Not shown once older than InsulinStatus.MaxShowMinutes.</summary>
        public InsulinStatus Insulin;
        /// <summary>Newest pump event Tandem holds, from the local tconnectsync log; null if unknown.</summary>
        public DateTimeOffset? PumpData;
        /// <summary>True when PumpData came from Gluroo's treatments (approximate, may read older) rather than the local tconnectsync log.</summary>
        public bool PumpDataApprox;
        public void Accept(Reading reading, string source = "Gluroo")
        {
            Error = false;
            if (reading == null) { Status = "No readings returned · waiting for CGM data"; return; }
            if (Reading != null && reading.Time < Reading.Time) { Status = "Server returned older data · last reading kept"; return; }
            Reading = reading; Status = source + " connected · click-through locked";
        }
    }
}
