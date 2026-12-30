using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace N8
{
    /// <summary>Insulin on board as the site reports it (Gluroo, Loop, AndroidAPS, Trio or OpenAPS devicestatus), plus when we fetched it.</summary>
    public sealed class InsulinStatus
    {
        public double Iob;
        public DateTimeOffset Fetched;
        /// <summary>An IOB value older than this is not shown; it decays too much to be meaningful.</summary>
        public const int MaxShowMinutes = 25;
        public static InsulinStatus Parse(string json, DateTimeOffset now)
        {
            object parsed;
            try { parsed = new JavaScriptSerializer { MaxJsonLength = 65536 }.DeserializeObject(json); }
            catch (ArgumentException) { throw new FormatException("Invalid JSON response."); }
            var records = parsed as object[];
            if (records == null && parsed is Dictionary<string, object>) records = new[] { parsed };
            if (records == null) throw new FormatException("Expected device status.");
            foreach (var item in records)
            {
                var record = item as Dictionary<string, object>;
                if (record == null) continue;
                // Gluroo: "glurooIob". Loop: loop.iob.iob. AndroidAPS, Trio and OpenAPS: openaps.iob.iob (an object, or a list whose first entry is now).
                object value = record.ContainsKey("glurooIob") ? record["glurooIob"] : null;
                if (value == null) value = Dig(record, "loop", "iob", "iob");
                if (value == null) value = Dig(record, "openaps", "iob", "iob");
                if (value == null) continue;
                double iob;
                if (!double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out iob) ||
                    double.IsNaN(iob) || iob < -10 || iob > 100)
                    throw new FormatException("Implausible IOB.");
                return new InsulinStatus { Iob = iob, Fetched = now };
            }
            return null;
        }
        private static object Dig(Dictionary<string, object> record, params string[] keys)
        {
            object at = record;
            foreach (var key in keys)
            {
                var list = at as object[];
                if (list != null) at = list.Length > 0 ? list[0] : null;
                var map = at as Dictionary<string, object>;
                if (map == null || !map.ContainsKey(key)) return null;
                at = map[key];
            }
            return at is Dictionary<string, object> || at is object[] ? null : at;
        }
        public bool IsShowable(DateTimeOffset now) { return now - Fetched < TimeSpan.FromMinutes(MaxShowMinutes); }
        public string IobText()
        {
            string text = Iob.ToString("0.00", CultureInfo.InvariantCulture);
            return text == "-0.00" ? "0.00" : text;
        }
    }

    /// <summary>Reads, locally and read-only, when Tandem last received pump data, from tconnectsync's own log.</summary>
    public static class PumpSync
    {
        /// <summary>Above this, insulin data is probably missing recent doses; Tandem's phone app normally uploads about hourly.</summary>
        public const int LateMinutes = 75;
        private static readonly Regex Iso = new Regex(@"cur_max_date: (\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2}))");
        private static readonly Regex Epoch = new Regex(@"cur_max_date: (\d{9,11})(?:\.\d+)?\b");
        public static string DefaultFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tconnectsync"); } }
        /// <summary>Newest "cur_max_date" in the text (time of the newest pump event Tandem holds), or null.</summary>
        public static DateTimeOffset? Latest(string text)
        {
            DateTimeOffset? best = null;
            foreach (Match m in Iso.Matches(text))
            {
                DateTimeOffset t;
                if (DateTimeOffset.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out t) && (best == null || t > best)) best = t;
            }
            foreach (Match m in Epoch.Matches(text))
            {
                long seconds;
                if (long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                {
                    var t = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    if (best == null || t > best) best = t;
                }
            }
            return best;
        }
        /// <summary>
        /// Fallback for PCs without tconnectsync: time of the newest pump-sourced basal or bolus in Gluroo's treatments.
        /// Basal records can be up to ~30 minutes apart when the rate is steady, so this can read older than the truth, never newer.
        /// </summary>
        public static DateTimeOffset? NewestPumpTreatment(string json, DateTimeOffset now)
        {
            object parsed;
            try { parsed = new JavaScriptSerializer { MaxJsonLength = 65536 }.DeserializeObject(json); }
            catch (ArgumentException) { throw new FormatException("Invalid JSON response."); }
            var records = parsed as object[];
            if (records == null) throw new FormatException("Expected a JSON array.");
            DateTimeOffset? best = null;
            foreach (var item in records)
            {
                var record = item as Dictionary<string, object>;
                if (record == null) continue;
                string type = record.ContainsKey("eventType") ? Convert.ToString(record["eventType"]) : "";
                if (type.IndexOf("Basal", StringComparison.OrdinalIgnoreCase) < 0 && type.IndexOf("Bolus", StringComparison.OrdinalIgnoreCase) < 0) continue;
                // Hand-entered records are not pump data.
                string by = record.ContainsKey("enteredBy") ? Convert.ToString(record["enteredBy"]) : "";
                if (by != "System" && by.IndexOf("tconnectsync", StringComparison.OrdinalIgnoreCase) < 0 && by.IndexOf("Tandem", StringComparison.OrdinalIgnoreCase) < 0) continue;
                DateTimeOffset t;
                if (!record.ContainsKey("created_at") || !DateTimeOffset.TryParse(Convert.ToString(record["created_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) continue;
                if (t > now.AddMinutes(2)) continue;
                if (best == null || t > best) best = t;
            }
            return best;
        }
        public static DateTimeOffset? Read(string folder)
        {
            DateTimeOffset? best = null;
            foreach (string name in new[] { "sync.log", "sync.previous.log" })
            {
                try
                {
                    var t = Latest(Tail(Path.Combine(folder, name), 262144));
                    if (t != null && (best == null || t > best)) best = t;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return best;
        }
        private static string Tail(string path, int bytes)
        {
            if (!File.Exists(path)) return "";
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, stream.Length - bytes);
                stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[stream.Length - start];
                int read = 0, n;
                while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
        }
    }

    /// <summary>
    /// "Pump data late" notice: says once when no new pump data has arrived for a while, so insulin on board is not silently
    /// out of date. A notification, not an alarm; it says nothing about dosing. Same rules as PumpAlert in the Android app.
    /// Thresholds from 22 days of this household's tconnectsync logs: the exact age (local log) passed 90 minutes about once
    /// in 4-5 days, always a real stall. The approximate age (newest pump treatment on the site) runs up to ~30 minutes older,
    /// because steady basal records are that far apart; at 90 minutes it would have fired about 3 times a day, at 90 + 30 about
    /// as often as the exact age at 90. So the approximate age gets ApproxExtraMinutes more.
    /// </summary>
    public sealed class PumpAlert
    {
        public const int DefaultMinutes = 90;
        public const int ApproxExtraMinutes = 30;
        public const int NightStartHour = 22, NightEndHour = 7;
        /// <summary>The pump time must have been checked this recently, so a failed refresh never reads as late pump data.</summary>
        public const int CheckedWithinMinutes = 20;
        private bool told;

        public static bool IsNight(int localHour) { return localHour >= NightStartHour || localHour < NightEndHour; }
        public static int Limit(int minutes, bool approx) { return minutes + (approx ? ApproxExtraMinutes : 0); }

        /// <summary>
        /// Minutes since the newest pump data when the notice should show now, else null. Shows once per late spell: it rearms when
        /// the age drops below the limit (new data) or the notice is turned off. Overnight (unless atNight) it waits, then shows at 07:00
        /// if still late. checkedAt: when the pump time was last read successfully; connected: glucose polling is working.
        /// </summary>
        public int? Check(DateTimeOffset now, int localHour, DateTimeOffset? pumpData, bool approx, DateTimeOffset? checkedAt, bool connected, int minutes, bool atNight)
        {
            if (minutes <= 0 || pumpData == null) { told = false; return null; }
            double age = (now - pumpData.Value).TotalMinutes;
            if (age < Limit(minutes, approx)) { told = false; return null; }
            if (told || !connected || checkedAt == null || now - checkedAt.Value > TimeSpan.FromMinutes(CheckedWithinMinutes)) return null;
            if (!atNight && IsNight(localHour)) return null;
            told = true;
            return (int)age;
        }

        public static string Message(int ageMinutes, bool approx)
        {
            string age = ageMinutes >= 60 ? (ageMinutes / 60) + " h " + (ageMinutes % 60) + " m" : ageMinutes + " m";
            return "No new pump data for " + (approx ? "about " : "") + age + ", so insulin on board may be missing recent doses. " +
                "Check that the pump's phone app (for Tandem, the Mobi or t:slim app) is open and connected.";
        }
    }
}
