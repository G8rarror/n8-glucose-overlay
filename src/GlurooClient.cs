using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace N8
{
    public sealed class ApiException : Exception
    {
        public readonly int StatusCode;
        public ApiException(int status) : base("Gluroo request failed.") { StatusCode = status; }
    }
    public sealed class GlurooClient : IDisposable
    {
        /// <summary>About 30 minutes of 5-minute CGM readings, for delta and forecast. Still one request per poll.</summary>
        public const int HistoryCount = 6;
        /// <summary>Readings fetched per poll: the trend uses the newest 30 minutes; the sensor-quality check looks back further. Still one request.</summary>
        public const int FetchCount = SensorQuality.ReadingsNeeded;
        private readonly HttpClient http;
        public GlurooClient() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { }
        internal GlurooClient(HttpMessageHandler handler)
        {
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(130) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("N8GlucoseOverlay/1.2");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }
        /// <summary>Records requested by the one-off treatments check. Only used by --treatments-check.</summary>
        public const int TreatmentsCount = 100;
        public const int TreatmentsMaxBytes = 1048576;
        public async Task<Reading> FetchAsync(string server, string header, CancellationToken cancel)
        {
            string json = await GetAsync(server, header, "/api/v1/entries.json?count=" + FetchCount, 65536, cancel).ConfigureAwait(false);
            return Reading.Parse(json, DateTimeOffset.UtcNow);
        }
        /// <summary>Gluroo's insulin on board, from the documented devicestatus endpoint. GET only.</summary>
        public async Task<InsulinStatus> FetchIobAsync(string server, string header, CancellationToken cancel)
        {
            string json = await GetAsync(server, header, "/api/v1/devicestatus.json?count=1", 65536, cancel).ConfigureAwait(false);
            return InsulinStatus.Parse(json, DateTimeOffset.UtcNow);
        }
        /// <summary>Newest pump basal/bolus time from Gluroo, for PCs without tconnectsync. GET only, 5 records.</summary>
        public async Task<DateTimeOffset?> FetchPumpDataTimeAsync(string server, string header, CancellationToken cancel)
        {
            string json = await GetAsync(server, header, "/api/v1/treatments.json?count=5", 65536, cancel).ConfigureAwait(false);
            return PumpSync.NewestPumpTreatment(json, DateTimeOffset.UtcNow);
        }
        /// <summary>Raw JSON from the documented treatments endpoint. GET only; never posts, edits or deletes.</summary>
        public Task<string> FetchTreatmentsJsonAsync(string server, string header, CancellationToken cancel)
        {
            return GetAsync(server, header, "/api/v1/treatments.json?count=" + TreatmentsCount, TreatmentsMaxBytes, cancel);
        }
        /// <summary>Days of history the "fit to my data" step downloads, and the most it will read.</summary>
        public const int FitDays = 30, HistoryMaxBytes = 16 * 1024 * 1024;
        /// <summary>CGM entries since a time, for fitting the estimate. One GET, only when the user asks for a fit.</summary>
        public Task<string> FetchHistoryJsonAsync(string server, string header, DateTimeOffset since, CancellationToken cancel)
        {
            int count = (int)Math.Ceiling((DateTimeOffset.UtcNow - since).TotalDays * 300) + 50;
            return GetAsync(server, header, "/api/v1/entries.json?count=" + count + "&find[date][$gte]=" + since.ToUnixTimeMilliseconds(), HistoryMaxBytes, cancel, 120);
        }
        private async Task<string> GetAsync(string server, string header, string pathAndQuery, int maxBytes, CancellationToken cancel, int seconds = 15)
        {
            server = Credentials.ValidateServer(server);
            header = Credentials.Credential(header);
            using (var request = new HttpRequestMessage(HttpMethod.Get, server + pathAndQuery))
            {
                // An access token goes in the Authorization header (never the URL, where server logs would keep it); a secret as the SHA-1 api-secret header.
                if (Credentials.IsToken(header)) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", header.Substring(Credentials.TokenPrefix.Length));
                else request.Headers.Add("api-secret", header);
                using (var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                headersTimeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode) throw new ApiException((int)response.StatusCode);
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                        if (response.Content.Headers.ContentLength > maxBytes) throw new FormatException("Response too large.");
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var buffer = new MemoryStream())
                        {
                            byte[] block = new byte[4096];
                            int count;
                            while ((count = await stream.ReadAsync(block, 0, block.Length, timeout.Token).ConfigureAwait(false)) > 0)
                            {
                                if (buffer.Length + count > maxBytes) throw new FormatException("Response too large.");
                                buffer.Write(block, 0, count);
                            }
                            return Encoding.UTF8.GetString(buffer.ToArray());
                        }
                    }
                }
                }
            }
        }
        public void Dispose() { http.Dispose(); }
    }

    public sealed class PollPolicy
    {
        public DateTimeOffset Next = DateTimeOffset.MinValue;
        public DateTimeOffset LastAttempt = DateTimeOffset.MinValue;
        public bool Unauthorized;
        /// <summary>Consecutive refused sign-ins (Dexcom Share). Reset by a successful poll.</summary>
        public int AuthFailures;
        private int failures;
        public bool CanPoll(DateTimeOffset now) { return !Unauthorized && now >= Next && now - LastAttempt >= TimeSpan.FromSeconds(120); }
        public void Begin(DateTimeOffset now, int seconds) { LastAttempt = now; Next = now.AddSeconds(Math.Max(120, seconds)); }
        public void Success() { failures = 0; AuthFailures = 0; }
        /// <summary>Sign-ins Dexcom refuses before N8 stops and asks for the login again. Dexcom has refused good passwords now and then,
        /// so one refusal is not final; a few, spaced 15, 30 and 60 minutes apart, are, which keeps a wrong password from locking the account.</summary>
        public const int MaxAuthFailures = 4;
        /// <summary>A refused sign-in: waits 15, 30, then 60 minutes; the fourth in a row stops until the login is saved again. Returns the wait in minutes, or 0 when stopped.</summary>
        public int AuthRefused(DateTimeOffset now)
        {
            AuthFailures = Math.Min(AuthFailures + 1, MaxAuthFailures);
            if (AuthFailures >= MaxAuthFailures) { Unauthorized = true; return 0; }
            int minutes = 15 << (AuthFailures - 1);
            var retry = now.AddMinutes(minutes);
            if (retry > Next) Next = retry;
            return minutes;
        }
        /// <summary>Dexcom posts about every 5 minutes; poll again shortly after the next reading is due.</summary>
        public const int CgmCycleSeconds = 315;
        /// <summary>
        /// After a successful poll, aligns the next one to the CGM cycle instead of a fixed interval.
        /// minSeconds (the PollSeconds setting, floored at 120) is never undercut. A late reading retries at that floor;
        /// no data, or a reading over 15 minutes old (signal loss), falls back to 5 minutes. A future-dated reading is capped at 6 minutes.
        /// </summary>
        public void Schedule(DateTimeOffset now, DateTimeOffset? newestReading, int minSeconds)
        {
            int min = Math.Max(120, minSeconds);
            var floor = LastAttempt.AddSeconds(min);
            if (newestReading == null || now - newestReading.Value > TimeSpan.FromMinutes(15)) { Next = LastAttempt.AddSeconds(Math.Max(min, 300)); return; }
            var expected = newestReading.Value.AddSeconds(CgmCycleSeconds);
            var cap = LastAttempt.AddSeconds(Math.Max(min, 360));
            Next = expected <= floor ? floor : (expected < cap ? expected : cap);
        }
        public void Fail(int status, DateTimeOffset now)
        {
            if (status == 401 || status == 403) { Unauthorized = true; return; }
            if (status == 429) { Next = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero).AddSeconds(5); return; }
            failures = Math.Min(failures + 1, 4);
            var retry = now.AddSeconds(Math.Min(900, 120 * Math.Pow(2, failures - 1)));
            if (retry > Next) Next = retry;
        }
    }

    public sealed class RateRecord
    {
        public long NextTicks { get; set; }
        public long AttemptTicks { get; set; }
        public bool Unauthorized { get; set; }
        public int AuthFailures { get; set; }
        public static RateRecord From(PollPolicy p) { return new RateRecord { NextTicks = p.Next.UtcTicks, AttemptTicks = p.LastAttempt.UtcTicks, Unauthorized = p.Unauthorized, AuthFailures = p.AuthFailures }; }
        public PollPolicy ToPolicy() { return new PollPolicy { Next = new DateTimeOffset(NextTicks, TimeSpan.Zero), LastAttempt = new DateTimeOffset(AttemptTicks, TimeSpan.Zero), Unauthorized = Unauthorized, AuthFailures = Math.Max(0, Math.Min(PollPolicy.MaxAuthFailures, AuthFailures)) }; }
    }

    /// <summary>Persisted per-origin request cooldowns, shared by the overlay and the treatments check.</summary>
    public static class RateFile
    {
        public static Dictionary<string, RateRecord> Load(string path, string server)
        {
            if (!File.Exists(path)) return new Dictionary<string, RateRecord>();
            try
            {
                var value = new JavaScriptSerializer().Deserialize<Dictionary<string, RateRecord>>(File.ReadAllText(path));
                if (value == null) throw new FormatException();
                foreach (var record in value.Values) record.ToPolicy();
                return value;
            }
            catch (Exception)
            {
                // An unreadable budget file is not permission to immediately retry.
                var conservative = new Dictionary<string, RateRecord>();
                if (!string.IsNullOrEmpty(server)) conservative[server] = RateRecord.From(new PollPolicy { Next = DateTimeOffset.UtcNow.AddMinutes(15) });
                return conservative;
            }
        }
        public static void Save(string path, Dictionary<string, RateRecord> rates)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + ".tmp";
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(rates));
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
    }
}
