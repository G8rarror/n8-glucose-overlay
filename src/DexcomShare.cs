using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace N8
{
    /// <summary>A Dexcom Share error. Auth: the sign-in was refused. Locked: Dexcom stopped sign-ins for a while (too many attempts).</summary>
    public sealed class ShareException : Exception
    {
        public readonly string Code;
        public readonly int StatusCode;
        public ShareException(string code, int status) : base("Dexcom Share request failed: " + (code ?? "HTTP " + status)) { Code = code; StatusCode = status; }
        public bool Locked { get { return Code != null && Code.IndexOf("MaxAttempts", StringComparison.OrdinalIgnoreCase) >= 0; } }
        public bool Auth
        {
            get
            {
                if (Locked) return true;
                if (Code == null) return false;
                return Code == "AccountPasswordInvalid" || Code == "AccountNotFound" || Code.StartsWith("SSO_Authenticate", StringComparison.Ordinal) || Code == "InvalidPassword";
            }
        }
        public bool Session { get { return Code == "SessionNotValid" || Code == "SessionIdNotFound"; } }
    }

    /// <summary>
    /// Reads the newest CGM readings straight from Dexcom Share, for families without Nightscout. Share is Dexcom's follow service;
    /// this interface is unofficial and undocumented (the same one Nightscout's bridge, pydexcom and Home Assistant use) and may change.
    /// It needs the login of the account that shares (Share on, at least one follower), not a follower's.
    /// Requests: sign in by stored account ID (the first time, look the ID up by username), then one read per poll.
    /// The session is reused until Dexcom says it expired. Nothing is ever written to Dexcom.
    /// </summary>
    public sealed class DexcomShareClient : IDisposable
    {
        public const int MaxBytes = 65536;
        private const string NullId = "00000000-0000-0000-0000-000000000000";
        private readonly HttpClient http;
        private readonly string region, username, password;
        private string sessionId;
        /// <summary>The account ID, known after the first successful sign-in; save it so later sign-ins skip the username lookup.</summary>
        public string AccountId { get; private set; }
        public DexcomShareClient(string region, string credential, string accountId) : this(region, credential, accountId, new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { }
        internal DexcomShareClient(string region, string credential, string accountId, HttpMessageHandler handler)
        {
            if (Array.IndexOf(Credentials.ShareRegions, region) < 0) throw new ArgumentException("Unknown Dexcom Share region.");
            this.region = region;
            Credentials.ShareLogin(credential, out username, out password);
            AccountId = IsId(accountId) ? accountId.ToLowerInvariant() : null;
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("N8GlucoseOverlay/1.6");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }
        public static string BaseUrl(string region)
        {
            return region == "jp" ? "https://share.dexcom.jp/ShareWebServices/Services/" : region == "ous" ? "https://shareous1.dexcom.com/ShareWebServices/Services/" : "https://share2.dexcom.com/ShareWebServices/Services/";
        }
        /// <summary>The application IDs Dexcom's own apps send, as used by pydexcom and the Nightscout bridge.</summary>
        public static string ApplicationId(string region) { return region == "jp" ? "d8665ade-9673-4e27-9ff6-92db4ce13d13" : "d89443d2-327c-4a6f-89e5-496bbb0317db"; }
        public static bool IsId(string text) { return text != null && Regex.IsMatch(text, @"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z") && text != NullId; }
        /// <summary>Newest reading with the same analysis as Nightscout readings (trend, estimate, sensor-quality check), or null when Share has none.</summary>
        /// <param name="count">Readings to ask for: the usual few, or up to 288 (24 hours) to fill a gap in LocalHistory.</param>
        public async Task<Reading> FetchAsync(CancellationToken cancel, int count = SensorQuality.ReadingsNeeded)
        {
            if (sessionId == null) await SignInAsync(cancel).ConfigureAwait(false);
            count = Math.Max(SensorQuality.ReadingsNeeded, Math.Min(288, count));
            string json = null;
            bool expired = false;
            try { json = await ReadAsync(cancel, count).ConfigureAwait(false); }
            catch (ShareException ex)
            {
                if (!ex.Session) throw;
                expired = true;
            }
            if (expired)
            {
                // Sessions expire; sign in again once and retry.
                sessionId = null;
                await SignInAsync(cancel).ConfigureAwait(false);
                json = await ReadAsync(cancel, count).ConfigureAwait(false);
            }
            return Parse(json, DateTimeOffset.UtcNow);
        }
        private Task<string> ReadAsync(CancellationToken cancel, int count)
        {
            return PostAsync("Publisher/ReadPublisherLatestGlucoseValues?sessionId=" + Uri.EscapeDataString(sessionId) + "&minutes=1440&maxCount=" + count, null, cancel);
        }
        private async Task SignInAsync(CancellationToken cancel)
        {
            var js = new JavaScriptSerializer();
            string app = ApplicationId(region);
            if (AccountId == null)
            {
                string id = Id(await PostAsync("General/AuthenticatePublisherAccount", js.Serialize(new Dictionary<string, string> { { "accountName", username }, { "password", password }, { "applicationId", app } }), cancel).ConfigureAwait(false));
                if (id == null) throw new ShareException("AccountPasswordInvalid", 500);
                AccountId = id;
            }
            string session = Id(await PostAsync("General/LoginPublisherAccountById", js.Serialize(new Dictionary<string, string> { { "accountId", AccountId }, { "password", password }, { "applicationId", app } }), cancel).ConfigureAwait(false));
            if (session == null) throw new ShareException("AccountPasswordInvalid", 500);
            sessionId = session;
        }
        /// <summary>Share answers IDs as a JSON string; the all-zero ID means refused.</summary>
        private static string Id(string json)
        {
            string text;
            try { text = new JavaScriptSerializer().DeserializeObject(json) as string; }
            catch (ArgumentException) { return null; }
            return IsId(text) ? text.ToLowerInvariant() : null;
        }
        private async Task<string> PostAsync(string pathAndQuery, string body, CancellationToken cancel)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl(region) + pathAndQuery))
            {
                request.Content = new StringContent(body ?? "", Encoding.UTF8, "application/json");
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                    {
                        if (response.Content.Headers.ContentLength > MaxBytes) throw new FormatException("Response too large.");
                        string text;
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var buffer = new MemoryStream())
                        {
                            byte[] block = new byte[4096];
                            int count;
                            while ((count = await stream.ReadAsync(block, 0, block.Length, timeout.Token).ConfigureAwait(false)) > 0)
                            {
                                if (buffer.Length + count > MaxBytes) throw new FormatException("Response too large.");
                                buffer.Write(block, 0, count);
                            }
                            text = Encoding.UTF8.GetString(buffer.ToArray());
                        }
                        if (!response.IsSuccessStatusCode) throw new ShareException(ErrorCode(text), (int)response.StatusCode);
                        return text;
                    }
                }
            }
        }
        /// <summary>Share errors come back as HTTP 500 with {"Code":"SessionIdNotFound",...}; null when the body is not that.</summary>
        internal static string ErrorCode(string body)
        {
            try
            {
                var map = new JavaScriptSerializer().DeserializeObject(body) as Dictionary<string, object>;
                object code;
                if (map != null && map.TryGetValue("Code", out code) && code is string && Regex.IsMatch((string)code, @"\A[A-Za-z_]{1,80}\z")) return (string)code;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return null;
        }
        private static readonly string[] TrendNames = { "None", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown", "NotComputable", "RateOutOfRange" };
        /// <summary>Parses Share's [{"WT":"Date(ms)","Value":120,"Trend":"Flat"},...] into an analysed newest reading. Trend may be a name or (older servers) a number.</summary>
        public static Reading Parse(string json, DateTimeOffset now)
        {
            object parsed;
            try { parsed = new JavaScriptSerializer { MaxJsonLength = MaxBytes }.DeserializeObject(json); }
            catch (ArgumentException) { throw new FormatException("Invalid JSON response."); }
            var array = parsed as object[];
            if (array == null) throw new FormatException("Expected a JSON array.");
            var readings = new List<Reading>();
            foreach (var item in array)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                int value;
                object v, wt, trend;
                if (!entry.TryGetValue("Value", out v) || !int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out value) || value < 1 || value > 1000) continue;
                if (!entry.TryGetValue("WT", out wt) || !(wt is string)) continue;
                var m = Regex.Match((string)wt, @"Date\((\d{1,15})(?:[+-]\d{4})?\)");
                if (!m.Success) continue;
                var time = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                if (time > now.AddMinutes(2)) continue;
                string direction = null;
                if (entry.TryGetValue("Trend", out trend) && trend != null)
                {
                    int n;
                    string t = Convert.ToString(trend, CultureInfo.InvariantCulture);
                    if (int.TryParse(t, out n)) direction = n >= 0 && n < TrendNames.Length ? TrendNames[n] : null;
                    else if (Array.IndexOf(TrendNames, t) >= 0) direction = t;
                }
                readings.Add(new Reading { Mgdl = value, Time = time, Direction = direction });
            }
            if (array.Length > 0 && readings.Count == 0) throw new FormatException("No valid CGM entry or timestamp.");
            if (readings.Count == 0) return null;
            var ordered = new List<Reading>();
            foreach (var r in readings.OrderByDescending(r => r.Time))
                if (ordered.Count == 0 || (ordered[ordered.Count - 1].Time - r.Time).TotalSeconds >= 30) ordered.Add(r);
            var newest = Reading.AnalyzeNewest(ordered, null);
            newest.Recent = ordered;
            return newest;
        }
        public void Dispose() { http.Dispose(); }
    }
}
