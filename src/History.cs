using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace N8
{
    /// <summary>
    /// CGM readings kept on this PC so the estimate can be fitted without a Nightscout or Gluroo site: every reading a poll
    /// returns (Share or Nightscout), plus any imported Dexcom Clarity export. Stores time and mg/dL only, one line each,
    /// beside settings.json; nothing else from any source is kept. Readings older than KeepDays are dropped.
    /// </summary>
    public sealed class LocalHistory
    {
        public const string FileName = "cgm-history.csv", Header = "time_utc,mgdl";
        public const int KeepDays = 90;
        public readonly string FilePath;
        private List<KeyValuePair<DateTimeOffset, int>> rows;
        private DateTimeOffset lastTrim = DateTimeOffset.MinValue;
        private readonly object gate = new object();

        public LocalHistory(string root) { FilePath = Path.Combine(root, FileName); }

        private void Load()
        {
            if (rows != null) return;
            rows = new List<KeyValuePair<DateTimeOffset, int>>();
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadLines(FilePath))
                {
                    var parts = line.Split(',');
                    DateTimeOffset t; int g;
                    if (parts.Length >= 2 && DateTimeOffset.TryParseExact(parts[0], "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t) &&
                        int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out g) && g >= 1 && g <= 1000)
                        rows.Add(new KeyValuePair<DateTimeOffset, int>(t, g));
                }
                rows = Dedupe(rows);
            }
            catch (Exception) { }
        }

        private static List<KeyValuePair<DateTimeOffset, int>> Dedupe(IEnumerable<KeyValuePair<DateTimeOffset, int>> source)
        {
            var d = new List<KeyValuePair<DateTimeOffset, int>>();
            foreach (var r in source.OrderBy(r => r.Key))
                if (d.Count == 0 || (r.Key - d[d.Count - 1].Key).TotalSeconds >= 30) d.Add(r);
            return d;
        }

        private static string Line(KeyValuePair<DateTimeOffset, int> r)
        {
            return r.Key.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "," + r.Value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Adds readings not already kept (same time within 30 seconds). Returns how many were new. Never throws.</summary>
        public int Merge(IEnumerable<Reading> readings, DateTimeOffset now)
        {
            if (readings == null) return 0;
            lock (gate)
            {
                try
                {
                    Load();
                    var cutoff = now.AddDays(-KeepDays);
                    var add = new List<KeyValuePair<DateTimeOffset, int>>();
                    foreach (var r in readings)
                        if (r != null && r.Mgdl >= 1 && r.Mgdl <= 1000 && r.Time >= cutoff && r.Time <= now.AddMinutes(2) && !Has(r.Time))
                            add.Add(new KeyValuePair<DateTimeOffset, int>(r.Time, r.Mgdl));
                    add = Dedupe(add);
                    bool trim = now - lastTrim > TimeSpan.FromDays(1) && rows.Count > 0 && rows[0].Key < cutoff;
                    if (add.Count == 0 && !trim) return 0;
                    bool append = !trim && File.Exists(FilePath) && (rows.Count == 0 || add[0].Key > rows[rows.Count - 1].Key);
                    rows = Dedupe(rows.Concat(add));
                    if (trim || !append) { rows = rows.Where(r => r.Key >= cutoff).ToList(); lastTrim = now; }
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    if (append) File.AppendAllText(FilePath, string.Join("\r\n", add.Select(Line)) + "\r\n", new UTF8Encoding(false));
                    else
                    {
                        string temporary = FilePath + ".tmp";
                        File.WriteAllText(temporary, Header + "\r\n" + string.Join("", rows.Select(r => Line(r) + "\r\n")), new UTF8Encoding(false));
                        if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null); else File.Move(temporary, FilePath);
                    }
                    return add.Count;
                }
                catch (Exception) { rows = null; return 0; }
            }
        }

        private bool Has(DateTimeOffset t)
        {
            int lo = 0, hi = rows.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                double s = (rows[mid].Key - t).TotalSeconds;
                if (Math.Abs(s) < 30) return true;
                if (s < 0) lo = mid + 1; else hi = mid - 1;
            }
            return false;
        }

        /// <summary>Kept readings since a time, oldest first.</summary>
        public List<Reading> Since(DateTimeOffset since)
        {
            lock (gate)
            {
                Load();
                return rows.Where(r => r.Key >= since).Select(r => new Reading { Time = r.Key, Mgdl = r.Value }).ToList();
            }
        }

        public DateTimeOffset? Newest { get { lock (gate) { Load(); return rows.Count == 0 ? (DateTimeOffset?)null : rows[rows.Count - 1].Key; } } }

        /// <summary>Days covered by kept readings since a time (first to last), 0 when fewer than two.</summary>
        public double Days(DateTimeOffset since)
        {
            lock (gate)
            {
                Load();
                var r = rows.Where(x => x.Key >= since).ToList();
                return r.Count < 2 ? 0 : (r[r.Count - 1].Key - r[0].Key).TotalDays;
            }
        }

        /// <summary>
        /// How many readings a Share poll should ask for: the usual few, or enough to fill the gap since the newest kept reading
        /// (Share holds 24 hours, at most 288 readings), so time the PC was asleep or off is not lost.
        /// </summary>
        public int ShareCount(DateTimeOffset now)
        {
            var newest = Newest;
            double minutes = newest == null ? 1440 : (now - newest.Value).TotalMinutes;
            int wanted = (int)Math.Ceiling(Math.Min(1440, Math.Max(0, minutes)) / 5) + 2;
            return Math.Max(SensorQuality.ReadingsNeeded, Math.Min(288, wanted));
        }
    }

    /// <summary>
    /// Reads glucose readings from a Dexcom Clarity CSV export ("Export" in Clarity). Only three columns are read: the
    /// timestamp, the event type and the glucose value, and only EGV rows are kept. Patient, device and transmitter columns
    /// and the name/date-of-birth rows at the top are never read or stored. Clarity times are local wall-clock times with no
    /// offset; they are converted with the given time zone (this PC's), which also handles daylight-saving changes.
    /// </summary>
    public static class ClarityImport
    {
        public sealed class Result
        {
            public List<Reading> Readings = new List<Reading>();
            public int Skipped;
            public bool Mmol;
        }

        /// <summary>Throws FormatException when the file is not a Clarity export this can read.</summary>
        public static Result Parse(TextReader reader, TimeZoneInfo zone)
        {
            var result = new Result();
            string line = reader.ReadLine();
            if (line == null) throw new FormatException("The file is empty.");
            var header = Split(line.TrimStart('\uFEFF'));
            int ts = header.FindIndex(h => h.StartsWith("Timestamp", StringComparison.OrdinalIgnoreCase));
            int type = header.FindIndex(h => h.Equals("Event Type", StringComparison.OrdinalIgnoreCase));
            int mg = header.FindIndex(h => h.StartsWith("Glucose Value (mg/dL)", StringComparison.OrdinalIgnoreCase));
            int mm = header.FindIndex(h => h.StartsWith("Glucose Value (mmol/L)", StringComparison.OrdinalIgnoreCase));
            if (ts < 0 || type < 0 || (mg < 0 && mm < 0)) throw new FormatException("This is not a Dexcom Clarity CSV export (expected Timestamp, Event Type and Glucose Value columns).");
            result.Mmol = mg < 0;
            int value = mg >= 0 ? mg : mm, need = Math.Max(ts, Math.Max(type, value));
            while ((line = reader.ReadLine()) != null)
            {
                var f = Split(line);
                if (f.Count <= need || !f[type].Equals("EGV", StringComparison.OrdinalIgnoreCase)) continue;
                DateTime local; double v;
                if (!DateTime.TryParseExact(f[ts], new[] { "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out local) ||
                    !double.TryParse(f[value], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) { result.Skipped++; continue; } // "High"/"Low" readings have no number.
                int mgdl = (int)Math.Round(result.Mmol ? v * 18.0182 : v);
                if (mgdl < 1 || mgdl > 1000) { result.Skipped++; continue; }
                DateTimeOffset utc;
                try
                {
                    local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
                    // The repeated hour when clocks go back is ambiguous; standard time is assumed. A skipped hour cannot occur in real data.
                    if (zone.IsInvalidTime(local)) { result.Skipped++; continue; }
                    utc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
                }
                catch (ArgumentException) { result.Skipped++; continue; }
                result.Readings.Add(new Reading { Time = utc, Mgdl = mgdl });
            }
            return result;
        }

        /// <summary>
        /// Whole hours to add to imported times so they line up with readings already kept (for an export made in another time
        /// zone). 0 when there is too little overlap to tell, or when 0 fits best.
        /// </summary>
        public static int OffsetHours(List<Reading> imported, List<Reading> kept)
        {
            if (kept.Count < 50 || imported.Count < 50) return 0;
            var times = kept.Select(r => r.Time).ToArray();
            var values = kept.Select(r => r.Mgdl).ToArray();
            int best = 0, bestHits = -1, zeroHits = 0;
            for (int h = -14; h <= 14; h++)
            {
                int hits = 0;
                foreach (var r in imported)
                {
                    var t = r.Time.AddHours(h);
                    int i = Array.BinarySearch(times, t);
                    if (i < 0) i = ~i;
                    for (int k = Math.Max(0, i - 1); k <= Math.Min(times.Length - 1, i); k++)
                        if (Math.Abs((times[k] - t).TotalSeconds) <= 150 && values[k] == r.Mgdl) { hits++; break; }
                }
                if (h == 0) zeroHits = hits;
                if (hits > bestHits) { best = h; bestHits = hits; }
            }
            // Only move when the shifted times clearly match better and match a fair share of the overlap.
            return best != 0 && bestHits >= 20 && bestHits > 2 * zeroHits ? best : 0;
        }

        /// <summary>Splits one CSV line, honouring double quotes.</summary>
        internal static List<string> Split(string line)
        {
            var fields = new List<string>();
            var b = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { b.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else b.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { fields.Add(b.ToString().Trim()); b.Clear(); }
                else b.Append(c);
            }
            fields.Add(b.ToString().Trim());
            return fields;
        }
    }
}
