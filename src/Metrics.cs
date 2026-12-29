using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace N8
{
    /// <summary>
    /// What the overlay currently knows, copied on the UI thread once a second. Immutable, so the
    /// exporter thread can read it without locks. Ages are worked out at scrape time from the timestamps.
    /// </summary>
    public sealed class MetricsSnapshot
    {
        public bool Demo, Offline, LowNotice;
        public int? Mgdl;
        public double? Delta, Estimate, EstimateLow, EstimateHigh, Iob;
        /// <summary>5/10/15-minute estimates (Reading.ShortHorizons) and ranges; entries are null when unknown.</summary>
        public double?[] Ahead = new double?[Reading.ShortHorizons.Length], AheadLow = new double?[Reading.ShortHorizons.Length], AheadHigh = new double?[Reading.ShortHorizons.Length];
        public string Direction;
        /// <summary>Sensor-quality code of the newest fresh reading ("ok", "jump", ...); null when unknown.</summary>
        public string Quality;
        public DateTimeOffset? ReadingTime, PumpData;
        public bool PumpDataApprox;
        public int StaleMinutes = 10;

        public static MetricsSnapshot From(DisplayState state, Settings settings, DateTimeOffset now)
        {
            var s = new MetricsSnapshot { Demo = state.Demo, Offline = state.Error, StaleMinutes = settings.StaleMinutes };
            // Simulated readings are never exported.
            if (state.Demo) return s;
            var r = state.Reading;
            if (r != null)
            {
                bool stale = r.IsStale(now, settings.StaleMinutes);
                s.Mgdl = r.Mgdl; s.ReadingTime = r.Time; s.Direction = r.Direction;
                if (!stale)
                {
                    s.Delta = r.Delta;
                    if (r.Quality != null) s.Quality = r.Quality.Code;
                    if (r.Forecast != null && r.ForecastLow != null && r.ForecastHigh != null) { s.Estimate = r.Forecast; s.EstimateLow = r.ForecastLow; s.EstimateHigh = r.ForecastHigh; }
                    if (r.Ahead != null && r.AheadLow != null && r.AheadHigh != null)
                        for (int i = 0; i < s.Ahead.Length && i < r.Ahead.Length; i++) { s.Ahead[i] = r.Ahead[i]; s.AheadLow[i] = r.AheadLow[i]; s.AheadHigh[i] = r.AheadHigh[i]; }
                    // Same condition as the overlay's "Below 70 possible" / "check finger stick" line.
                    s.LowNotice = !state.Error && (r.LowNow || r.LowInMinutes != null);
                }
            }
            if (state.Insulin != null && state.Insulin.IsShowable(now)) s.Iob = state.Insulin.Iob;
            s.PumpData = state.PumpData; s.PumpDataApprox = state.PumpDataApprox;
            return s;
        }

        /// <summary>
        /// Prometheus text exposition format 0.0.4. A series is left out when its value is unknown,
        /// so Grafana shows a gap rather than a made-up number.
        /// </summary>
        public string Render(DateTimeOffset now, string version)
        {
            var b = new StringBuilder();
            Gauge(b, "n8_overlay_info", "N8 Glucose Overlay exporter. Display only, not an alarm.", "{version=\"" + version + "\"}", 1);
            Gauge(b, "n8_overlay_demo", "1 while the overlay shows simulated readings (nothing else is exported then).", null, Demo ? 1 : 0);
            Gauge(b, "n8_offline", "1 when the last request to Nightscout/Gluroo failed.", null, Offline ? 1 : 0);
            bool stale = ReadingTime == null || now - ReadingTime.Value >= TimeSpan.FromMinutes(StaleMinutes);
            Gauge(b, "n8_stale", "1 when there is no reading or the newest is older than the overlay's stale limit.", null, stale ? 1 : 0);
            Gauge(b, "n8_low_notice", "1 while the overlay shows its below-70 or check-finger-stick notice.", null, LowNotice ? 1 : 0);
            if (Mgdl != null)
            {
                Gauge(b, "n8_glucose_mgdl", "Newest CGM glucose, mg/dL.", null, Mgdl.Value);
                Gauge(b, "n8_glucose_reading_timestamp_seconds", "Measurement time of the newest CGM reading, Unix seconds.", null, ReadingTime.Value.ToUnixTimeMilliseconds() / 1000.0);
                Gauge(b, "n8_glucose_reading_age_seconds", "Seconds since the newest CGM reading was measured.", null, Math.Max(0, (now - ReadingTime.Value).TotalSeconds));
                Gauge(b, "n8_glucose_trend", "CGM trend arrow: -3 double down to +3 double up; the label carries the Nightscout name.",
                    "{direction=\"" + Safe(Direction ?? "None") + "\"}", TrendCode(Direction));
            }
            if (Quality != null) Gauge(b, "n8_sensor_quality_flag", "1 while a sensor-quality check pauses the estimate text (kind: jump, resumed, above_range, below_range); 0 with kind ok.", "{kind=\"" + Safe(Quality) + "\"}", Quality == "ok" ? 0 : 1);
            if (Delta != null) Gauge(b, "n8_glucose_delta_mgdl", "Change since the previous reading, mg/dL per 5 minutes.", null, Delta.Value);
            if (Estimate != null)
            {
                Gauge(b, "n8_estimate_20m_mgdl", "Overlay's estimate of glucose 20 minutes after the newest reading, mg/dL.", null, Estimate.Value);
                Gauge(b, "n8_estimate_20m_low_mgdl", "Low edge of the estimate's 80% range, mg/dL.", null, EstimateLow.Value);
                Gauge(b, "n8_estimate_20m_high_mgdl", "High edge of the estimate's 80% range, mg/dL.", null, EstimateHigh.Value);
            }
            // The same estimates at every horizon, one series per minutes label (20 repeats the series above).
            var shown = Enumerable.Range(0, Ahead.Length).Where(i => Ahead[i] != null && AheadLow[i] != null && AheadHigh[i] != null).ToList();
            if (shown.Count > 0 || Estimate != null)
            {
                Func<int, string> label = m => "{minutes=\"" + m + "\"}";
                var mids = shown.Select(i => new KeyValuePair<string, double>(label(Reading.ShortHorizons[i]), Ahead[i].Value)).ToList();
                var lows = shown.Select(i => new KeyValuePair<string, double>(label(Reading.ShortHorizons[i]), AheadLow[i].Value)).ToList();
                var highs = shown.Select(i => new KeyValuePair<string, double>(label(Reading.ShortHorizons[i]), AheadHigh[i].Value)).ToList();
                if (Estimate != null)
                {
                    string l = label(Reading.ForecastMinutes);
                    mids.Add(new KeyValuePair<string, double>(l, Estimate.Value)); lows.Add(new KeyValuePair<string, double>(l, EstimateLow.Value)); highs.Add(new KeyValuePair<string, double>(l, EstimateHigh.Value));
                }
                Gauges(b, "n8_estimate_mgdl", "Overlay's estimate of glucose this many minutes after the newest reading, mg/dL.", mids);
                Gauges(b, "n8_estimate_low_mgdl", "Low edge of the estimate's 80% range, mg/dL.", lows);
                Gauges(b, "n8_estimate_high_mgdl", "High edge of the estimate's 80% range, mg/dL.", highs);
            }
            if (Iob != null) Gauge(b, "n8_iob_units", "Insulin on board reported by the site, units.", null, Iob.Value);
            if (PumpData != null)
            {
                Gauge(b, "n8_pump_data_age_seconds", "Seconds since the newest pump event the overlay knows of.", null, Math.Max(0, (now - PumpData.Value).TotalSeconds));
                Gauge(b, "n8_pump_data_approx", "1 when pump data age comes from the site's treatments rather than the local tconnectsync log.", null, PumpDataApprox ? 1 : 0);
            }
            return b.ToString();
        }

        public static int TrendCode(string direction)
        {
            switch (direction)
            {
                case "DoubleUp": return 3;
                case "SingleUp": return 2;
                case "FortyFiveUp": return 1;
                case "FortyFiveDown": return -1;
                case "SingleDown": return -2;
                case "DoubleDown": return -3;
                default: return 0;
            }
        }
        private static string Safe(string text) { return new string(text.Where(c => char.IsLetterOrDigit(c)).Take(32).ToArray()); }
        private static void Gauge(StringBuilder b, string name, string help, string labels, double value)
        {
            b.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            b.Append("# TYPE ").Append(name).Append(" gauge\n");
            b.Append(name).Append(labels ?? "").Append(' ').Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }
        private static void Gauges(StringBuilder b, string name, string help, List<KeyValuePair<string, double>> samples)
        {
            if (samples.Count == 0) return;
            b.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            b.Append("# TYPE ").Append(name).Append(" gauge\n");
            foreach (var s in samples) b.Append(name).Append(s.Key).Append(' ').Append(s.Value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }
    }

    /// <summary>
    /// Read-only Prometheus endpoint: GET /metrics on the chosen port. Only addresses in the allow list get an answer;
    /// anyone else is disconnected without a byte. A plain socket listener, so no URL reservation or admin rights are needed
    /// (the Windows Firewall rule is separate). Never touches the network otherwise.
    /// </summary>
    public sealed class MetricsExporter : IDisposable
    {
        private TcpListener listener;
        private readonly HashSet<IPAddress> allowed;
        private MetricsSnapshot snapshot = new MetricsSnapshot();
        private readonly string version;
        public int Port { get; private set; }
        public int Served, Refused;

        public MetricsExporter(int port, IEnumerable<IPAddress> allowFrom, string versionText, IPAddress bind = null)
        {
            Port = port; version = versionText;
            allowed = new HashSet<IPAddress>(allowFrom.Select(Normalize));
            listener = new TcpListener(bind ?? IPAddress.Any, port);
            listener.Start(16);
            if (port == 0) Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task.Run(() => AcceptLoop());
        }
        public void Update(MetricsSnapshot next) { Volatile.Write(ref snapshot, next); }

        /// <summary>"192.168.0.50, 10.0.0.2" → addresses. Single IPv4/IPv6 addresses only: no ranges, wildcards or host names.</summary>
        public static List<IPAddress> ParseAllowList(string text)
        {
            var list = new List<IPAddress>();
            foreach (var part in (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                IPAddress ip;
                if (!IPAddress.TryParse(part, out ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast) || part.Contains("/"))
                    throw new ArgumentException("Allowed addresses must be single IP addresses, such as 192.168.0.50.");
                list.Add(ip);
            }
            if (list.Count == 0) throw new ArgumentException("Enter the IP address of the Prometheus server allowed to read the metrics.");
            return list;
        }
        private static IPAddress Normalize(IPAddress ip) { return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip; }

        private async Task AcceptLoop()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (listener == null) return; continue; }
                catch (InvalidOperationException) { return; }
                var _ = Task.Run(() => Serve(client));
            }
        }
        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var remote = Normalize(((IPEndPoint)client.Client.RemoteEndPoint).Address);
                    if (!allowed.Contains(remote)) { Interlocked.Increment(ref Refused); return; }
                    var stream = client.GetStream();
                    var buffer = new byte[4096]; int read = 0;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        while (read < buffer.Length)
                        {
                            int n = await stream.ReadAsync(buffer, read, buffer.Length - read, timeout.Token).ConfigureAwait(false);
                            if (n == 0) break;
                            read += n;
                            if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n")) break;
                        }
                    }
                    string firstLine = Encoding.ASCII.GetString(buffer, 0, read).Split('\n')[0].Trim();
                    var parts = firstLine.Split(' ');
                    bool ok = parts.Length == 3 && parts[0] == "GET" && (parts[1] == "/metrics" || parts[1].StartsWith("/metrics?", StringComparison.Ordinal));
                    string body = ok ? Volatile.Read(ref snapshot).Render(DateTimeOffset.UtcNow, version) : "Not found. Use GET /metrics.\n";
                    var bodyBytes = Encoding.UTF8.GetBytes(body);
                    string head = (ok ? "HTTP/1.1 200 OK" : "HTTP/1.1 404 Not Found") + "\r\nContent-Type: " + (ok ? "text/plain; version=0.0.4; charset=utf-8" : "text/plain; charset=utf-8") +
                        "\r\nContent-Length: " + bodyBytes.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    var headBytes = Encoding.ASCII.GetBytes(head);
                    await stream.WriteAsync(headBytes, 0, headBytes.Length).ConfigureAwait(false);
                    await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length).ConfigureAwait(false);
                    if (ok) Interlocked.Increment(ref Served);
                }
                catch (Exception) { }
            }
        }
        public void Dispose()
        {
            var l = listener; listener = null;
            if (l != null) l.Stop();
        }
    }
}
