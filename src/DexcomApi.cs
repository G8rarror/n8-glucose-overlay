using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace N8
{
    /// <summary>A Dexcom API v3 error. Error is Dexcom's OAuth error name when it sent one; never a token.</summary>
    public sealed class DexcomApiException : Exception
    {
        public readonly int StatusCode;
        public readonly string Error;
        public DexcomApiException(int status, string error) : base("Dexcom API request failed: " + (error ?? "HTTP " + status)) { StatusCode = status; Error = error; }
    }

    /// <summary>
    /// Scaffold for Dexcom's official API v3, for history only: it is delayed (about 1 hour in the US, 3 hours elsewhere),
    /// so it can never drive the live overlay, but it can supply 30+ days of readings for the estimate fit without Nightscout.
    /// Needs a developer app registered at developer.dexcom.com (the Limited tier allows up to 5 users, enough for one family)
    /// with the loopback redirect URI below. The client secret is read from the N8_DEXCOM_CLIENT_SECRET environment variable
    /// and is never written anywhere; tokens live in memory for one run and are never saved. Read only: GET /egvs.
    /// </summary>
    public sealed class DexcomApiClient : IDisposable
    {
        public const string SecretVariable = "N8_DEXCOM_CLIENT_SECRET";
        public const int MaxBytes = 16 * 1024 * 1024;
        public const int MaxWindowDays = 30;
        public static readonly string[] Regions = { "us", "eu", "jp", "sandbox" };
        private readonly HttpClient http;
        private readonly string region, clientId, clientSecret, redirectUri;

        public DexcomApiClient(string region, string clientId, string clientSecret, string redirectUri)
            : this(region, clientId, clientSecret, redirectUri, new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { }
        internal DexcomApiClient(string region, string clientId, string clientSecret, string redirectUri, HttpMessageHandler handler)
        {
            if (Array.IndexOf(Regions, region) < 0) throw new ArgumentException("Unknown Dexcom API region.");
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) throw new ArgumentException("Client ID and secret are required.");
            ValidateRedirect(redirectUri);
            this.region = region; this.clientId = clientId.Trim(); this.clientSecret = clientSecret.Trim(); this.redirectUri = redirectUri;
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("N8GlucoseOverlay/1.6");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }

        public static string Host(string region)
        {
            return region == "eu" ? "https://api.dexcom.eu" : region == "jp" ? "https://api.dexcom.jp" : region == "sandbox" ? "https://sandbox-api.dexcom.com" : "https://api.dexcom.com";
        }

        /// <summary>Only a loopback http address with an explicit port and a path: the code comes back to this PC and nowhere else.</summary>
        public static Uri ValidateRedirect(string redirectUri)
        {
            Uri uri;
            if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out uri) || uri.Scheme != "http" || !(uri.Host == "127.0.0.1" || uri.Host == "localhost")
                || uri.IsDefaultPort || uri.AbsolutePath.Length < 2 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
                throw new ArgumentException("The redirect must look like http://127.0.0.1:53682/callback and match the one registered with Dexcom.");
            return uri;
        }

        /// <summary>The page the parent signs in on. scope offline_access is the only scope v3 defines.</summary>
        public static string AuthorizeUrl(string region, string clientId, string redirectUri, string state)
        {
            return Host(region) + "/v3/oauth2/login?client_id=" + Uri.EscapeDataString(clientId) + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
                + "&response_type=code&scope=offline_access&state=" + Uri.EscapeDataString(state);
        }

        /// <summary>A fresh unguessable state value for one sign-in.</summary>
        public static string NewState()
        {
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public sealed class Tokens { public string AccessToken; public string RefreshToken; public int ExpiresIn; }

        internal Dictionary<string, string> TokenForm(string grantType, string value)
        {
            var form = new Dictionary<string, string> { { "client_id", clientId }, { "client_secret", clientSecret }, { "grant_type", grantType }, { "redirect_uri", redirectUri } };
            form[grantType == "refresh_token" ? "refresh_token" : "code"] = value;
            return form;
        }

        /// <summary>Trades the one-minute, single-use code for tokens.</summary>
        public Task<Tokens> ExchangeAsync(string code, CancellationToken cancel) { return TokenAsync(TokenForm("authorization_code", code), cancel); }
        /// <summary>Refresh tokens are single-use: the response carries the next one. Not used by the CLI (one run, no storage).</summary>
        public Task<Tokens> RefreshAsync(string refreshToken, CancellationToken cancel) { return TokenAsync(TokenForm("refresh_token", refreshToken), cancel); }

        private async Task<Tokens> TokenAsync(Dictionary<string, string> form, CancellationToken cancel)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, Host(region) + "/v3/oauth2/token"))
            {
                request.Content = new FormUrlEncodedContent(form);
                string body = await SendAsync(request, cancel).ConfigureAwait(false);
                var map = Json(body) as Dictionary<string, object>;
                object access, refresh, expires;
                if (map == null || !map.TryGetValue("access_token", out access) || !(access is string) || ((string)access).Length == 0) throw new FormatException("Dexcom sent no access token.");
                int seconds;
                return new Tokens
                {
                    AccessToken = (string)access,
                    RefreshToken = map.TryGetValue("refresh_token", out refresh) ? refresh as string : null,
                    ExpiresIn = map.TryGetValue("expires_in", out expires) && int.TryParse(Convert.ToString(expires, CultureInfo.InvariantCulture), out seconds) ? seconds : 0
                };
            }
        }

        /// <summary>Query windows of at most 30 days (the v3 limit), oldest first, covering start to end.</summary>
        public static List<KeyValuePair<DateTime, DateTime>> Windows(DateTime startUtc, DateTime endUtc)
        {
            var list = new List<KeyValuePair<DateTime, DateTime>>();
            for (var from = startUtc; from < endUtc; from = from.AddDays(MaxWindowDays))
                list.Add(new KeyValuePair<DateTime, DateTime>(from, from.AddDays(MaxWindowDays) < endUtc ? from.AddDays(MaxWindowDays) : endUtc));
            return list;
        }

        public static string EgvsPath(DateTime startUtc, DateTime endUtc)
        {
            const string f = "yyyy-MM-dd'T'HH:mm:ss";
            return "/v3/users/self/egvs?startDate=" + startUtc.ToString(f, CultureInfo.InvariantCulture) + "&endDate=" + endUtc.ToString(f, CultureInfo.InvariantCulture);
        }

        /// <summary>Every reading from start to end (UTC), newest first and deduplicated; nothing analysed.</summary>
        public async Task<List<Reading>> FetchEgvsAsync(string accessToken, DateTime startUtc, DateTime endUtc, CancellationToken cancel)
        {
            var all = new List<Reading>();
            foreach (var w in Windows(startUtc, endUtc))
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, Host(region) + EgvsPath(w.Key, w.Value)))
                {
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                    all.AddRange(ParseEgvs(await SendAsync(request, cancel).ConfigureAwait(false)));
                }
            }
            var ordered = new List<Reading>();
            foreach (var r in all.OrderByDescending(r => r.Time))
                if (ordered.Count == 0 || (ordered[ordered.Count - 1].Time - r.Time).TotalSeconds >= 30) ordered.Add(r);
            return ordered;
        }

        private static readonly string[] TrendNames = { "None", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown", "NotComputable", "RateOutOfRange" };

        /// <summary>
        /// Parses {"records":[{"systemTime":"2026-12-28T15:17:00","value":120,"trend":"fortyFiveUp",...}]}.
        /// systemTime is UTC without a zone; value can be null (no reading) and is then skipped. Trends map to Nightscout names.
        /// </summary>
        public static List<Reading> ParseEgvs(string json)
        {
            var map = Json(json) as Dictionary<string, object>;
            object recs;
            if (map == null || !map.TryGetValue("records", out recs) || !(recs is object[])) throw new FormatException("Expected {\"records\":[...]}.");
            var list = new List<Reading>();
            foreach (var item in (object[])recs)
            {
                var e = item as Dictionary<string, object>;
                object v, t, trend;
                int value;
                DateTime time;
                if (e == null || !e.TryGetValue("value", out v) || v == null || !int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out value) || value < 1 || value > 1000) continue;
                if (!e.TryGetValue("systemTime", out t) || !(t is string)
                    || !DateTime.TryParse((string)t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time)) continue;
                string direction = null;
                if (e.TryGetValue("trend", out trend) && trend is string)
                    direction = TrendNames.FirstOrDefault(n => string.Equals(n, (string)trend, StringComparison.OrdinalIgnoreCase));
                list.Add(new Reading { Mgdl = value, Time = new DateTimeOffset(time, TimeSpan.Zero), Direction = direction });
            }
            return list;
        }

        private static object Json(string text)
        {
            try { return new JavaScriptSerializer { MaxJsonLength = MaxBytes }.DeserializeObject(text); }
            catch (ArgumentException) { throw new FormatException("Invalid JSON response."); }
            catch (InvalidOperationException) { throw new FormatException("Invalid JSON response."); }
        }

        private async Task<string> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
            {
                if (response.Content.Headers.ContentLength > MaxBytes) throw new FormatException("Response too large.");
                string text;
                using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var buffer = new MemoryStream())
                {
                    byte[] block = new byte[16384];
                    int count;
                    while ((count = await stream.ReadAsync(block, 0, block.Length, cancel).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + count > MaxBytes) throw new FormatException("Response too large.");
                        buffer.Write(block, 0, count);
                    }
                    text = Encoding.UTF8.GetString(buffer.ToArray());
                }
                if (!response.IsSuccessStatusCode) throw new DexcomApiException((int)response.StatusCode, ErrorName(text));
                return text;
            }
        }

        /// <summary>The OAuth "error" name (for example invalid_grant), or null. Descriptions are not kept in case they echo a value.</summary>
        internal static string ErrorName(string body)
        {
            try
            {
                var map = new JavaScriptSerializer().DeserializeObject(body) as Dictionary<string, object>;
                object e;
                if (map != null && map.TryGetValue("error", out e) && e is string && Regex.IsMatch((string)e, @"\A[A-Za-z_]{1,60}\z")) return (string)e;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return null;
        }

        /// <summary>Splits a query string into decoded names and values.</summary>
        internal static Dictionary<string, string> Query(string query)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in (query ?? "").TrimStart('?').Split('&'))
            {
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                string name = Uri.UnescapeDataString((eq < 0 ? part : part.Substring(0, eq)).Replace('+', ' '));
                string value = eq < 0 ? "" : Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                if (!d.ContainsKey(name)) d[name] = value;
            }
            return d;
        }

        /// <summary>
        /// Waits on the loopback redirect for Dexcom's answer and returns the code. Other requests (favicon, wrong path) get a 404
        /// and the wait goes on; a wrong state or an error answer stops the sign-in.
        /// </summary>
        internal static async Task<string> WaitForCodeAsync(Uri redirect, string state, TimeSpan timeout)
        {
            var listener = new TcpListener(redirect.Host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(redirect.Host), redirect.Port);
            listener.Start();
            try
            {
                var deadline = DateTime.UtcNow + timeout;
                while (true)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero) throw new TimeoutException("No Dexcom sign-in came back in time.");
                    var accept = listener.AcceptTcpClientAsync();
                    if (await Task.WhenAny(accept, Task.Delay(left)).ConfigureAwait(false) != accept) throw new TimeoutException("No Dexcom sign-in came back in time.");
                    using (var client = accept.Result)
                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = 5000;
                        string line = ReadRequestLine(stream);
                        var m = line == null ? null : Regex.Match(line, @"\AGET (/[^ ?]*)(\?[^ ]*)? HTTP/1\.[01]\z");
                        if (m == null || !m.Success || !string.Equals(m.Groups[1].Value, redirect.AbsolutePath, StringComparison.Ordinal)) { Respond(stream, "404 Not Found", "Not found."); continue; }
                        var q = Query(m.Groups[2].Value);
                        string got, code;
                        if (!q.TryGetValue("state", out got) || got != state) { Respond(stream, "400 Bad Request", "This sign-in did not come from N8. Nothing was used."); throw new InvalidOperationException("The sign-in answer had the wrong state; ignored."); }
                        if (q.ContainsKey("error")) { Respond(stream, "200 OK", "Dexcom did not grant access. You can close this tab."); throw new DexcomApiException(400, Regex.IsMatch(q["error"], @"\A[A-Za-z_]{1,60}\z") ? q["error"] : "error"); }
                        if (!q.TryGetValue("code", out code) || code.Length == 0) { Respond(stream, "400 Bad Request", "No code came back."); throw new FormatException("Dexcom sent no code."); }
                        Respond(stream, "200 OK", "N8 got the Dexcom sign-in. You can close this tab; the history download continues in the background.");
                        return code;
                    }
                }
            }
            finally { listener.Stop(); }
        }

        /// <summary>Reads the request head (up to the blank line, at most 16 KB) and returns its first line. Reading the whole head
        /// before answering keeps the browser from seeing a reset connection.</summary>
        private static string ReadRequestLine(Stream stream)
        {
            var bytes = new List<byte>();
            string first = null;
            int total = 0;
            try
            {
                int b;
                while ((b = stream.ReadByte()) >= 0 && ++total < 16384)
                {
                    if (b == '\r') continue;
                    if (b != '\n') { bytes.Add((byte)b); continue; }
                    if (bytes.Count == 0) break;
                    if (first == null) first = Encoding.ASCII.GetString(bytes.ToArray());
                    bytes.Clear();
                }
            }
            catch (IOException) { }
            return first;
        }

        private static void Respond(Stream stream, string status, string message)
        {
            string html = "<!doctype html><meta charset=\"utf-8\"><title>N8 Glucose Overlay</title><p style=\"font-family:Segoe UI,sans-serif\">" + WebUtilityEncode(message) + "</p>";
            byte[] body = Encoding.UTF8.GetBytes(html);
            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            try { stream.Write(head, 0, head.Length); stream.Write(body, 0, body.Length); stream.Flush(); }
            catch (IOException) { }
        }
        private static string WebUtilityEncode(string s) { return WebUtility.HtmlEncode(s); }

        public void Dispose() { http.Dispose(); }

        /// <summary>
        /// --dexcom-api-fit --client-id ID [--redirect http://127.0.0.1:53682/callback] [--region us|eu|jp|sandbox] [--days 30] [--output folder]
        /// Opens the Dexcom sign-in in the browser, downloads the history, runs the same fit as Settings and writes dexcom-api-fit.txt.
        /// Applies nothing and stores no token; this PC's saved fit is untouched.
        /// </summary>
        public static int Run(string[] args)
        {
            Func<string, string> arg = name => { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; };
            string folder = arg("--output") ?? Environment.CurrentDirectory;
            string reportPath = Path.Combine(folder, "dexcom-api-fit.txt");
            var b = new StringBuilder();
            Action<string> say = line => { b.AppendLine(line); Console.Error.WriteLine(line); };
            int code = 1;
            try
            {
                Directory.CreateDirectory(folder);
                string clientId = arg("--client-id"), redirect = arg("--redirect") ?? "http://127.0.0.1:53682/callback", region = arg("--region") ?? "us";
                string secret = Environment.GetEnvironmentVariable(SecretVariable);
                int days;
                if (!int.TryParse(arg("--days") ?? "30", NumberStyles.Integer, CultureInfo.InvariantCulture, out days) || days < 1 || days > 90) days = 30;
                if (string.IsNullOrWhiteSpace(clientId) || Array.IndexOf(Regions, region) < 0 || string.IsNullOrWhiteSpace(secret))
                {
                    say("usage: --dexcom-api-fit --client-id ID [--redirect http://127.0.0.1:53682/callback] [--region us|eu|jp|sandbox] [--days 30] [--output folder]");
                    say("Set the app's client secret in the " + SecretVariable + " environment variable first; N8 never saves it.");
                    code = 2;
                }
                else
                {
                    var uri = ValidateRedirect(redirect);
                    string state = NewState();
                    using (var client = new DexcomApiClient(region, clientId, secret, redirect))
                    {
                        var wait = WaitForCodeAsync(uri, state, TimeSpan.FromMinutes(5));
                        Process.Start(AuthorizeUrl(region, clientId, redirect, state));
                        say("Waiting for the Dexcom sign-in in the browser (5 minutes)...");
                        string authCode = wait.GetAwaiter().GetResult();
                        var tokens = client.ExchangeAsync(authCode, CancellationToken.None).GetAwaiter().GetResult();
                        var end = DateTime.UtcNow;
                        var readings = client.FetchEgvsAsync(tokens.AccessToken, end.AddDays(-days), end, CancellationToken.None).GetAwaiter().GetResult();
                        tokens = null; // never stored; dropped with this run
                        say("Dexcom API v3 (" + region + "): " + readings.Count + " readings" + (readings.Count > 0 ? " from " + readings[readings.Count - 1].Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " to " + readings[0].Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "") + ".");
                        say("The API is delayed (about 1 hour in the US, 3 hours elsewhere), so it is history only, never live.");
                        say("");
                        var current = FittedModelStore.Load(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "N8GlucoseOverlay"));
                        var result = ModelFitter.Fit(readings, current);
                        b.Append(Backtest.FitText(result, current));
                        b.AppendLine();
                        b.AppendLine("Nothing was applied: this PC's saved fit is unchanged, and no Dexcom token or secret was saved.");
                        code = result.Usable ? 0 : 1;
                    }
                }
            }
            catch (Exception ex) { say("Stopped: " + ex.GetType().Name + ": " + ex.Message); code = 1; }
            try { File.WriteAllText(reportPath, b.ToString(), new UTF8Encoding(false)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return code;
        }
    }
}
