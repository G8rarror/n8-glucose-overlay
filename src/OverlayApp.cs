using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace N8
{
    public sealed class OverlayApp : ApplicationContext
    {
        public Settings Config { get; private set; }
        public OverlayWindow Overlay { get; private set; }
        public Icon TrayIcon { get; private set; }
        public bool Demo { get; private set; }
        private readonly SettingsStore store;
        private readonly string ratesPath;
        private readonly Dictionary<string, RateRecord> rates;
        private PollPolicy policy;
        private readonly GlurooClient client = new GlurooClient();
        private readonly NotifyIcon tray;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly ToolStripMenuItem visibility, lockMenu;
        private SettingsWindow settingsWindow;
        private CancellationTokenSource request = new CancellationTokenSource();
        private string header;
        private bool busy, exiting;
        private DateTimeOffset previousPoll = DateTimeOffset.MinValue;
        private int generation, seconds;
        private DateTimeOffset demoTime = DateTimeOffset.MinValue;
        private readonly bool quiet;
        private readonly ForecastLog forecastLog;
        private readonly string root;
        private readonly ToolStripMenuItem fitMenu, unfitMenu, autoFitMenu, horizonMenu, pumpAlertMenu, pumpAtNightMenu;
        private readonly PumpAlert pumpAlert = new PumpAlert();
        /// <summary>When the pump-data time was last read successfully (local log or the site's treatments).</summary>
        private DateTimeOffset? pumpChecked;
        private bool fitting;
        private DateTimeOffset autoAttempt = DateTimeOffset.MinValue;
        private readonly LocalHistory history;
        /// <summary>
        /// Readings to fit on: the last FitDays kept on this PC, plus (for Nightscout or Gluroo) one history download, which is
        /// also kept so later fits need less. Dexcom Share has only 24 hours, so for Share this is LocalHistory alone.
        /// </summary>
        private async Task<List<Reading>> FitReadingsAsync()
        {
            var now = DateTimeOffset.UtcNow;
            if (!IsShare)
            {
                string json = await client.FetchHistoryJsonAsync(Config.Server, header, now.AddDays(-GlurooClient.FitDays), CancellationToken.None);
                var server = await Task.Run(() => Reading.ParseAll(json, DateTimeOffset.UtcNow));
                await Task.Run(() => history.Merge(server, DateTimeOffset.UtcNow));
            }
            return await Task.Run(() => history.Since(now.AddDays(-GlurooClient.FitDays)));
        }
        private double KeptDays { get { return history.Days(DateTimeOffset.UtcNow.AddDays(-GlurooClient.FitDays)); } }
        /// <summary>
        /// Automatic refit (Settings.AutoRefit; see ModelFitter.RefitDue for the schedule). Checked every 10 minutes; runs when due,
        /// at most one try a day, never while the site is pausing requests. For Share it waits until enough readings are kept.
        /// Changes only what ModelFitter.Decide allows.
        /// </summary>
        private async Task AutoRefitAsync()
        {
            var now = DateTimeOffset.UtcNow;
            if (!Config.AutoRefit || Demo || fitting || exiting || header == null || string.IsNullOrEmpty(Config.Server) || policy.Unauthorized) return;
            if (policy.Next - now > TimeSpan.FromMinutes(20) || now - autoAttempt < TimeSpan.FromDays(1)) return;
            if (IsShare && KeptDays < ModelFitter.MinDays) return;
            var current = LearnedEstimate.Current;
            if (!ModelFitter.RefitDue(now, current == null ? null : current.Fitted, AutoRefitLog.LastCheck(root))) return;
            autoAttempt = now; fitting = true; UpdateMenus();
            try
            {
                var readings = await FitReadingsAsync();
                if (exiting || !Config.AutoRefit) return;
                var result = await Task.Run(() => ModelFitter.Fit(readings, current));
                if (exiting || !ReferenceEquals(current, LearnedEstimate.Current)) return;
                var action = ModelFitter.Decide(result, current);
                if (action == ModelFitter.AutoAction.Use) { FittedModelStore.Save(root, result.Model); LearnedEstimate.Current = result.Model; }
                else if (action == ModelFitter.AutoAction.Revert) { FittedModelStore.Delete(root); LearnedEstimate.Current = null; }
                AutoRefitLog.Append(root, DateTimeOffset.UtcNow, action, result);
                string f = "0.0";
                if (!quiet && action == ModelFitter.AutoAction.Use)
                    tray.ShowBalloonTip(10000, "N8 · Estimate refitted", "Refit to the last " + result.Days.ToString("0", CultureInfo.InvariantCulture) + " days: average miss " + result.Model.FittedMiss.ToString(f, CultureInfo.InvariantCulture) +
                        " mg/dL (fit in use " + (result.CurrentMiss == null ? "none" : result.CurrentMiss.Value.ToString(f, CultureInfo.InvariantCulture)) + ", damped trend " + result.Model.DampedMiss.ToString(f, CultureInfo.InvariantCulture) + "). Low notices unchanged.", ToolTipIcon.Info);
                else if (!quiet && action == ModelFitter.AutoAction.Revert)
                    tray.ShowBalloonTip(10000, "N8 · Estimate reset", "The fitted estimate no longer beat the built-in damped trend on the last " + result.Days.ToString("0", CultureInfo.InvariantCulture) + " days, so the damped trend is shown again. Low notices unchanged.", ToolTipIcon.Info);
            }
            catch (ApiException ex) { if (ex.StatusCode == 429) Failure(429, "Daily API limit · paused until 00:00 UTC"); }
            catch (Exception) { }
            finally { fitting = false; if (!exiting) UpdateMenus(); }
        }
        private string EstimateSummary()
        {
            var m = LearnedEstimate.Current;
            if (m == null) return "Shown estimate: damped trend (built in). \"Fit estimate to my data…\" in the tray menu can fit one to this person's readings (" +
                KeptDays.ToString("0.0", CultureInfo.InvariantCulture) + " days saved on this PC).";
            var t = m.Fitted;
            string text = "Shown estimate: fitted" + (t == null ? "" : " on " + t.Value.ToLocalTime().ToString("yyyy-MM-dd")) + " to " + m.Days.ToString("0", CultureInfo.InvariantCulture) +
                " days of readings (average miss " + m.FittedMiss.ToString("0.0", CultureInfo.InvariantCulture) + " vs " + m.DampedMiss.ToString("0.0", CultureInfo.InvariantCulture) + " mg/dL for the damped trend).";
            if (t != null && DateTimeOffset.UtcNow - t.Value > TimeSpan.FromDays(45)) text += Config.AutoRefit ? " It is over 45 days old: newer fits have not scored better." : " It is over 45 days old; refit it.";
            return text;
        }
        private async Task FitAsync(bool confirmed = false)
        {
            if (fitting) return;
            if (IsShare && KeptDays < ModelFitter.MinDays)
            {
                MessageBox.Show("N8 has " + KeptDays.ToString("0.0", CultureInfo.InvariantCulture) + " days of readings saved on this PC; a fit needs " + ModelFitter.MinDays + ".\n\n" +
                    "Dexcom Share only keeps the last 24 hours, so N8 saves each reading as it arrives. Keep N8 running and it fits itself once there are enough (if automatic refit is on), " +
                    "or use \"Import Dexcom Clarity export…\" in the tray menu to add up to 90 days at once.", "N8 · Fit estimate", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!IsShare && (Demo || header == null || string.IsNullOrEmpty(Config.Server))) { MessageBox.Show("Connect a source in Settings first.", "N8 · Fit estimate", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (!IsShare && policy.Unauthorized) { MessageBox.Show("The site rejected the saved credential. Update it in Settings first.", "N8 · Fit estimate", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (!confirmed && MessageBox.Show((IsShare ? "N8 will fit the 20-minute estimate to the last " + GlurooClient.FitDays + " days of readings saved on this PC" :
                "N8 will download the last " + GlurooClient.FitDays + " days of CGM readings from " + Source + " (one request, a few MB), fit the 20-minute estimate to them on this PC,") +
                " and show how it scores on weeks it was not fitted on before you decide to use it.\n\nNothing is uploaded. Only times and glucose values are kept, on this PC. Low and high notices are not affected.\n\nContinue?",
                "N8 · Fit estimate", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            fitting = true; UpdateMenus();
            string title = "N8 · Fit estimate";
            try
            {
                var readings = await FitReadingsAsync();
                var inUse = LearnedEstimate.Current;
                var result = await Task.Run(() => ModelFitter.Fit(readings, inUse));
                string report = ModelFitter.Report(result, Config.Mmol);
                if (!result.Usable) { MessageBox.Show(report + "\nThe shown estimate is unchanged.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                if (MessageBox.Show(report + "\nShow the fitted estimate from now on?", title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                FittedModelStore.Save(root, result.Model);
                LearnedEstimate.Current = result.Model;
                MessageBox.Show("Done. The fitted estimate shows from the next reading." + (Config.AutoRefit ? " N8 checks weekly for a better fit." : " Refit now and then, or turn on automatic refit in the tray menu."), title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (ApiException ex)
            {
                if (ex.StatusCode == 429) Failure(429, "Daily API limit · paused until 00:00 UTC");
                MessageBox.Show(ex.StatusCode == 401 || ex.StatusCode == 403 ? "The site refused the history request (HTTP " + ex.StatusCode + "). Check the credential in Settings." :
                    ex.StatusCode == 429 ? "The site's daily request limit is used up. Try again after 00:00 UTC." : "The site answered HTTP " + ex.StatusCode + ". Try again later.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (FormatException) { MessageBox.Show("The reply was not a list of CGM readings the fit could read (or it was over 16 MB).", title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
            catch (Exception) { MessageBox.Show("Could not download or fit the history. Check the connection and try again later.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
            finally { fitting = false; if (!exiting) UpdateMenus(); }
        }
        private void StopFitted()
        {
            if (MessageBox.Show("Go back to the built-in damped-trend estimate? The saved fit is deleted; you can fit again at any time.", "N8 · Fit estimate", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { FittedModelStore.Delete(root); LearnedEstimate.Current = null; }
            catch (Exception) { MessageBox.Show("Could not delete the saved fit.", "N8 · Fit estimate"); }
            UpdateMenus();
        }
        /// <summary>
        /// Adds readings from a Dexcom Clarity CSV export to LocalHistory, so a fit can run at once instead of after two weeks.
        /// Only times and glucose values are read and kept (see ClarityImport); the file itself is not copied or changed.
        /// </summary>
        public async Task ImportClarityAsync(IWin32Window owner = null)
        {
            const string title = "N8 · Import Clarity export";
            string path;
            using (var dialog = new OpenFileDialog { Title = "Choose a Dexcom Clarity CSV export", Filter = "Clarity export (*.csv)|*.csv|All files (*.*)|*.*" })
            {
                try { dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads"; } catch (Exception) { }
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                path = dialog.FileName;
            }
            ClarityImport.Result parsed; int shift, added;
            try
            {
                parsed = await Task.Run(() => { using (var reader = new StreamReader(path, System.Text.Encoding.UTF8, true)) return ClarityImport.Parse(reader, TimeZoneInfo.Local); });
                var readings = parsed.Readings;
                shift = await Task.Run(() => ClarityImport.OffsetHours(readings, history.Since(DateTimeOffset.MinValue)));
                if (shift != 0) foreach (var r in readings) r.Time = r.Time.AddHours(shift);
                added = await Task.Run(() => history.Merge(readings, DateTimeOffset.UtcNow));
            }
            catch (FormatException ex) { MessageBox.Show(owner, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            catch (Exception) { MessageBox.Show(owner, "Could not read that file.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (parsed.Readings.Count == 0) { MessageBox.Show(owner, "The file has no glucose readings.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var first = parsed.Readings.Min(r => r.Time); var last = parsed.Readings.Max(r => r.Time);
            double kept = KeptDays;
            string text = "Read " + parsed.Readings.Count + " readings from " + first.ToLocalTime().ToString("yyyy-MM-dd") + " to " + last.ToLocalTime().ToString("yyyy-MM-dd") + "; " + added + " were new. " +
                "Readings older than " + LocalHistory.KeepDays + " days are not kept." + (shift != 0 ? "\n\nThe export's clock was " + Math.Abs(shift) + " h " + (shift > 0 ? "behind" : "ahead of") + " this PC's; its times were corrected." : "") +
                "\n\nOnly times and glucose values were read. Names, dates of birth and device details in the file were skipped and are not stored.\n\n" +
                "Saved on this PC: " + kept.ToString("0.0", CultureInfo.InvariantCulture) + " days of the last " + GlurooClient.FitDays + ".";
            if (kept < ModelFitter.MinDays || fitting) { MessageBox.Show(owner, text + (kept < ModelFitter.MinDays ? " A fit needs " + ModelFitter.MinDays + "." : ""), title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (MessageBox.Show(owner, text + "\n\nFit the estimate to them now?", title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) await FitAsync(true);
        }
        public OverlayApp(string dataRoot, bool demo, bool quietMode)
        {
            quiet = quietMode;
            root = dataRoot;
            history = new LocalHistory(dataRoot);
            LearnedEstimate.Current = FittedModelStore.Load(dataRoot);
            forecastLog = new ForecastLog(dataRoot);
            store = new SettingsStore(dataRoot); ratesPath = Path.Combine(dataRoot, "request-limits.json");
            string startupError = null;
            bool firstRun = !File.Exists(store.FilePath);
            try { Config = store.Load(); }
            catch (Exception) { Config = new Settings(); startupError = "Saved settings could not be read. Re-enter your connection in Settings."; }
            rates = LoadRates();
            Demo = demo;
            try { if (!string.IsNullOrEmpty(Config.ProtectedCredential)) { header = Credentials.Unprotect(Config.ProtectedCredential); Credentials.ValidateSource(Config.Server); if (Credentials.IsShare(Config.Server) != Credentials.IsShareCredential(header)) throw new ArgumentException(); } }
            catch (Exception) { header = null; startupError = "Saved credentials could not be opened. Enter them again in Settings."; }
            policy = PolicyFor(Config.Server);
            TrayIcon = MakeIcon();
            Overlay = new OverlayWindow(Config) { State = new DisplayState { Demo = Demo } };
            Overlay.PositionChanged = delegate { Config.X = Overlay.Left; Config.Y = Overlay.Top; SavePosition(); };
            Overlay.Hotkey = delegate(int id) { if (id == 1) ToggleLock(); else ToggleVisibility(); };
            var menu = new ContextMenuStrip();
            var title = menu.Items.Add("N8 Glucose Overlay"); title.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Settings…", null, delegate { OpenSettings(); });
            menu.Items.Add("Setup wizard…", null, delegate { OpenSetup(); });
            visibility = new ToolStripMenuItem("Hide overlay    Ctrl+Alt+H", null, delegate { ToggleVisibility(); }); menu.Items.Add(visibility);
            lockMenu = new ToolStripMenuItem("Click-through locked    Ctrl+Alt+G", null, delegate { ToggleLock(); }); menu.Items.Add(lockMenu);
            menu.Items.Add("Move to primary display", null, delegate
            {
                Config.X = Screen.PrimaryScreen.WorkingArea.Left + 24; Config.Y = Screen.PrimaryScreen.WorkingArea.Top + 24;
                Overlay.Apply(Config); SavePosition();
            });
            menu.Items.Add("Refresh when allowed", null, async delegate { await TickAsync(); });
            horizonMenu = new ToolStripMenuItem("Estimate shown");
            foreach (int choice in Settings.EstimateChoices)
            {
                int minutes = choice;
                horizonMenu.DropDownItems.Add(new ToolStripMenuItem(minutes + " minutes ahead", null, delegate
                {
                    Config.EstimateMinutes = minutes; SavePosition(); UpdateMenus(); Overlay.Render();
                }) { Tag = minutes });
            }
            menu.Items.Add(horizonMenu);
            menu.Items.Add("Forecast accuracy…", null, delegate
            {
                MessageBox.Show(forecastLog.Summarize(DateTimeOffset.UtcNow, 7).Report(Config.Mmol) + forecastLog.Arrival(DateTimeOffset.UtcNow, 7) + Environment.NewLine + EstimateSummary() + Environment.NewLine + Environment.NewLine + "Log: " + forecastLog.FilePath,
                    "N8 · Forecast accuracy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
            fitMenu = new ToolStripMenuItem("Fit estimate to my data…", null, async delegate { await FitAsync(); }); menu.Items.Add(fitMenu);
            unfitMenu = new ToolStripMenuItem("Stop using fitted estimate", null, delegate { StopFitted(); }); menu.Items.Add(unfitMenu);
            autoFitMenu = new ToolStripMenuItem("Refit estimate automatically", null, delegate
            {
                Config.AutoRefit = !Config.AutoRefit; SavePosition(); UpdateMenus();
                if (Config.AutoRefit) autoAttempt = DateTimeOffset.MinValue;
            });
            menu.Items.Add(autoFitMenu);
            menu.Items.Add("Import Dexcom Clarity export…", null, async delegate { await ImportClarityAsync(); });
            pumpAlertMenu = new ToolStripMenuItem("Pump data late notice");
            foreach (int choice in new[] { -1 }.Concat(Settings.PumpAlertChoices))
            {
                int minutes = choice;
                pumpAlertMenu.DropDownItems.Add(new ToolStripMenuItem(minutes < 0 ? "Off" : "After " + (minutes % 60 == 0 ? minutes / 60 + " hours" : minutes + " minutes"), null, delegate
                {
                    Config.PumpAlertMinutes = minutes; SavePosition(); UpdateMenus();
                }) { Tag = minutes });
            }
            pumpAlertMenu.DropDownItems.Add(new ToolStripSeparator());
            pumpAtNightMenu = new ToolStripMenuItem("Also overnight (22:00-07:00)", null, delegate { Config.PumpAlertAtNight = !Config.PumpAlertAtNight; SavePosition(); UpdateMenus(); });
            pumpAlertMenu.DropDownItems.Add(pumpAtNightMenu);
            menu.Items.Add(pumpAlertMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { ExitThread(); });
            tray = new NotifyIcon { Icon = TrayIcon, Text = "N8 Glucose Overlay", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenSettings(); };
            Overlay.Show(); Overlay.Apply(Config); UpdateMenus();
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            timer.Interval = 1000;
            timer.Tick += async delegate { await TickAsync(); };
            timer.Start();
            RestartMetrics();
            if (startupError != null && !quiet) MessageBox.Show(startupError, "N8 Glucose Overlay", MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (!Demo && header == null && !quiet) { if (firstRun) OpenSetup(); else OpenSettings(); }
        }
        private Dictionary<string, RateRecord> LoadRates() { return RateFile.Load(ratesPath, Config.Server); }
        private PollPolicy PolicyFor(string server)
        {
            RateRecord record;
            return server != null && rates.TryGetValue(server, out record) ? record.ToPolicy() : new PollPolicy();
        }
        private void SaveRates()
        {
            if (string.IsNullOrEmpty(Config.Server)) return;
            rates[Config.Server] = RateRecord.From(policy);
            RateFile.Save(ratesPath, rates);
        }
        public void ApplySettings(Settings next, bool demo)
        {
            next.Validate();
            string nextHeader = string.IsNullOrEmpty(next.ProtectedCredential) ? null : Credentials.Unprotect(next.ProtectedCredential);
            bool hostChanged = next.Server != Config.Server;
            bool connectionChanged = hostChanged || nextHeader != header;
            bool modeChanged = Demo != demo;
            if (Credentials.IsShare(next.Server) != (nextHeader != null && Credentials.IsShareCredential(nextHeader)) && nextHeader != null) throw new ArgumentException("Enter the login for this source.");
            // A different login or region may be a different account: look its ID up again.
            if (connectionChanged && next.ShareAccountId == Config.ShareAccountId) next.ShareAccountId = null;
            // Save first; failed writes leave the running configuration intact.
            store.Save(next);
            generation++; request.Cancel(); request.Dispose(); request = new CancellationTokenSource();
            if (hostChanged) policy = PolicyFor(next.Server);
            if (connectionChanged || next.ProtectedCredential != Config.ProtectedCredential) { policy.Unauthorized = false; policy.AuthFailures = 0; }
            if (connectionChanged && share != null) { share.Dispose(); share = null; }
            Config = next; header = nextHeader; Demo = demo;
            if (connectionChanged || modeChanged) Overlay.State = new DisplayState { Demo = demo };
            try { SaveRates(); }
            catch (Exception)
            {
                policy.Next = DateTimeOffset.UtcNow.AddMinutes(15);
                Overlay.State.Error = true; Overlay.State.Status = "Could not save request limit · paused 15m";
            }
            Overlay.Apply(Config); SavePosition(); UpdateMenus(); RestartMetrics();
            if (settingsWindow != null) settingsWindow.Text = "N8 Glucose Overlay · Settings";
            // The timer initiates the request after this event returns.
        }
        private void SavePosition()
        {
            try { store.Save(Config); }
            catch (Exception) { Overlay.State.Status = "Position could not be saved"; Overlay.State.Error = true; }
        }
        private void DisplayChanged(object sender, EventArgs e)
        {
            if (!Overlay.IsDisposed && Overlay.IsHandleCreated) Overlay.BeginInvoke(new Action(delegate { Overlay.ClampToScreen(); Overlay.Render(); SavePosition(); }));
        }
        private async Task TickAsync()
        {
            if (exiting) return;
            seconds++;
            if (seconds % 5 == 0) Overlay.KeepOnTop();
            if (seconds % 60 == 1) RefreshPumpData();
            if (seconds % 600 == 300) { var _ = AutoRefitAsync(); }
            var now = DateTimeOffset.UtcNow;
            if (Demo)
            {
                if (now - demoTime > TimeSpan.FromSeconds(120))
                {
                    demoTime = now;
                    Overlay.State.Reading = new Reading { Mgdl = 112, Direction = "Flat", Time = now.AddSeconds(-35), Delta = 2, Forecast = 120, ForecastLow = 108, ForecastHigh = 132 };
                    Overlay.State.Insulin = new InsulinStatus { Iob = 1.35, Fetched = now };
                    Overlay.State.PumpData = now.AddMinutes(-23);
                }
                Overlay.State.Demo = true; Overlay.State.Status = "SIMULATED · no connection to Nightscout"; Overlay.State.Error = false;
            }
            else if (header == null) { Overlay.State.Status = "Open tray Settings to connect"; }
            else if (policy.Unauthorized) { Overlay.State.Status = IsShare ? "Dexcom sign-in stopped · save the login in Settings" : "Authentication failed · update credentials"; Overlay.State.Error = true; }
            else if (!busy && policy.CanPoll(now))
            {
                busy = true;
                int currentGeneration = generation;
                policy.Begin(now, Config.PollSeconds);
                try
                {
                    // Persist the interval before sending, including across restart.
                    SaveRates();
                    Overlay.State.Status = "Connecting to " + Source + "…";
                    var reading = IsShare ? await ShareClient().FetchAsync(request.Token, history.ShareCount(now)) : await client.FetchAsync(Config.Server, header, request.Token);
                    if (exiting || generation != currentGeneration) return;
                    if (reading != null) history.Merge(reading.Recent, DateTimeOffset.UtcNow);
                    if (IsShare && share.AccountId != Config.ShareAccountId) { Config.ShareAccountId = share.AccountId; SavePosition(); }
                    // Arrival time is only meaningful when this PC was already polling; after start-up or sleep it would measure the gap instead.
                    if (reading != null && now - previousPoll <= TimeSpan.FromMinutes(10)) reading.Seen = DateTimeOffset.UtcNow;
                    previousPoll = now;
                    policy.Success(); Overlay.State.Accept(reading, Source);
                    if (reading != null && ReferenceEquals(Overlay.State.Reading, reading)) forecastLog.Record(reading, Overlay.State.Insulin, Overlay.State.PumpData);
                    policy.Schedule(DateTimeOffset.UtcNow, Overlay.State.Reading == null ? (DateTimeOffset?)null : Overlay.State.Reading.Time, Config.PollSeconds);
                    await RefreshIobAsync(currentGeneration);
                }
                catch (OperationCanceledException)
                {
                    if (!exiting && generation == currentGeneration) Failure(0, "Connection timed out · retry scheduled");
                }
                catch (ShareException ex)
                {
                    if (!exiting && generation == currentGeneration)
                    {
                        Overlay.State.Error = true;
                        if (ex.Locked) { policy.Unauthorized = true; Overlay.State.Status = "Dexcom paused sign-ins · wait, then save Settings"; }
                        else if (ex.Auth)
                        {
                            int wait = policy.AuthRefused(DateTimeOffset.UtcNow);
                            Overlay.State.Status = wait == 0 ? "Dexcom sign-in refused · update the login" : "Dexcom sign-in refused · retry in " + wait + "m";
                        }
                        else Failure(0, "Dexcom Share unavailable · retry scheduled");
                    }
                }
                catch (ApiException ex)
                {
                    if (!exiting && generation == currentGeneration)
                    {
                        string message = ex.StatusCode == 401 || ex.StatusCode == 403 ? "Authentication failed · update credentials" :
                            ex.StatusCode == 429 ? "Daily API limit · paused until 00:00 UTC" :
                            ex.StatusCode >= 300 && ex.StatusCode < 400 ? "Redirect blocked · check the site URL" :
                            ex.StatusCode == 404 ? "Endpoint unavailable · check the site URL" : Source + " unavailable · retry scheduled";
                        Failure(ex.StatusCode, message);
                    }
                }
                catch (FormatException) { if (!exiting && generation == currentGeneration) Failure(0, "Incompatible response · check connection"); }
                catch (Exception) { if (!exiting && generation == currentGeneration) Failure(0, "Connection unavailable · retry scheduled"); }
                finally
                {
                    busy = false;
                    if (!exiting && generation == currentGeneration)
                    {
                        try { SaveRates(); }
                        catch (Exception) { policy.Next = DateTimeOffset.UtcNow.AddMinutes(15); Overlay.State.Status = "Could not save request limit · paused 15m"; Overlay.State.Error = true; }
                    }
                }
            }
            else if (!busy && Overlay.State.Reading == null && !policy.Unauthorized && policy.AuthFailures == 0)
                Overlay.State.Status = "Next request " + policy.Next.ToLocalTime().ToString("HH:mm:ss") + " · request interval protected";
            if (!exiting)
            {
                Overlay.Render();
                if (metrics != null) metrics.Update(MetricsSnapshot.From(Overlay.State, Config, DateTimeOffset.UtcNow));
                var r = Overlay.State.Reading;
                var ins = Overlay.State.Insulin;
                string iob = ins != null && ins.IsShowable(DateTimeOffset.UtcNow) ? " · IOB " + ins.IobText() + "u" : "";
                string tip = "N8 · " + (Demo ? "DEMO · " : "") + (r == null ? Overlay.State.Status : r.Value(Config.Mmol) + " " + (Config.Mmol ? "mmol/L" : "mg/dL") + " " + r.Arrow + iob + " · " + OverlayWindow.Age(DateTimeOffset.UtcNow - r.Time) + (r.IsStale(DateTimeOffset.UtcNow, Config.StaleMinutes) ? " · STALE" : ""));
                tray.Text = tip.Substring(0, Math.Min(63, tip.Length));
            }
        }
        private MetricsExporter metrics;
        private string metricsKey;
        /// <summary>Why the metrics endpoint is not running, for the Settings tab; null when it runs or is off.</summary>
        public string MetricsProblem { get; private set; }
        public MetricsExporter Metrics { get { return metrics; } }
        private void RestartMetrics()
        {
            string key = Config.MetricsEnabled ? Config.MetricsPort + "|" + (Config.MetricsAllowFrom ?? "") : null;
            if (key == metricsKey && (metrics != null || key == null)) return;
            if (metrics != null) { metrics.Dispose(); metrics = null; }
            metricsKey = key; MetricsProblem = null;
            if (key == null) return;
            try
            {
                metrics = new MetricsExporter(Config.MetricsPort, MetricsExporter.ParseAllowList(Config.MetricsAllowFrom), Application.ProductVersion);
                metrics.Update(MetricsSnapshot.From(Overlay.State, Config, DateTimeOffset.UtcNow));
            }
            catch (Exception ex)
            {
                MetricsProblem = ex is System.Net.Sockets.SocketException ? "Port " + Config.MetricsPort + " is in use or blocked." : ex.Message;
                if (!quiet) tray.ShowBalloonTip(8000, "N8 · Prometheus metrics", "Metrics endpoint not started: " + MetricsProblem, ToolTipIcon.Warning);
            }
        }
        private string Source { get { return Credentials.SourceName(Config.Server); } }
        private bool IsShare { get { return Credentials.IsShare(Config.Server); } }
        private DexcomShareClient share;
        /// <summary>One Share client per saved login, so its session is reused between polls.</summary>
        private DexcomShareClient ShareClient()
        {
            if (share == null) share = new DexcomShareClient(Credentials.ShareRegion(Config.Server), header, Config.ShareAccountId);
            return share;
        }
        /// <summary>The saved Dexcom username, for the Settings window; null for other sources.</summary>
        public string ShareUsername
        {
            get
            {
                if (header == null || !Credentials.IsShareCredential(header)) return null;
                string u, p;
                try { Credentials.ShareLogin(header, out u, out p); return u; } catch (ArgumentException) { return null; }
            }
        }
        private void Failure(int status, string message)
        {
            policy.Fail(status, DateTimeOffset.UtcNow); Overlay.State.Error = true; Overlay.State.Status = message;
        }
        /// <summary>Second GET in the same poll, at most every IobPollSeconds. A failure only blanks IOB; glucose is unaffected.</summary>
        private async Task RefreshIobAsync(int currentGeneration)
        {
            var known = Overlay.State.Insulin;
            // Dexcom Share carries glucose only; a hidden insulin row needs no IOB or pump requests either.
            if (!Config.ShowsInsulinRow()) { Overlay.State.Insulin = null; return; }
            if (known != null && DateTimeOffset.UtcNow - known.Fetched < TimeSpan.FromSeconds(IobPollSeconds - 5)) return;
            try
            {
                var status = await client.FetchIobAsync(Config.Server, header, request.Token);
                if (!exiting && generation == currentGeneration && status != null) Overlay.State.Insulin = status;
                // No tconnectsync on this PC: estimate pump-data age from Gluroo. One more GET per IOB refresh.
                if (!localPumpLog)
                {
                    var pumpTime = await client.FetchPumpDataTimeAsync(Config.Server, header, request.Token);
                    if (!exiting && generation == currentGeneration && !localPumpLog) pumpChecked = DateTimeOffset.UtcNow;
                    if (!exiting && generation == currentGeneration && !localPumpLog && pumpTime != null) { Overlay.State.PumpData = pumpTime; Overlay.State.PumpDataApprox = true; }
                }
            }
            catch (ApiException ex) { if (ex.StatusCode == 429 && !exiting && generation == currentGeneration) Failure(429, "Daily API limit · paused until 00:00 UTC"); }
            catch (Exception) { }
        }
        private const int IobPollSeconds = 600;
        private bool localPumpLog;
        private void RefreshPumpData()
        {
            if (Demo) return;
            var latest = PumpSync.Read(PumpSync.DefaultFolder);
            localPumpLog = latest != null;
            if (latest != null) { Overlay.State.PumpData = latest; Overlay.State.PumpDataApprox = false; pumpChecked = DateTimeOffset.UtcNow; }
            CheckPumpAlert();
        }
        /// <summary>Once a minute: the "pump data late" tray notice (PumpAlert). Only where the insulin row is shown and glucose polling works.</summary>
        private void CheckPumpAlert()
        {
            var now = DateTimeOffset.UtcNow;
            bool connected = header != null && !policy.Unauthorized && !Overlay.State.Error && Config.ShowsInsulinRow();
            int minutes = Config.ShowsInsulinRow() ? Config.PumpAlertMinutes : -1;
            int? late = pumpAlert.Check(now, now.ToLocalTime().Hour, Overlay.State.PumpData, Overlay.State.PumpDataApprox, pumpChecked, connected, minutes, Config.PumpAlertAtNight);
            if (late != null && !quiet) tray.ShowBalloonTip(20000, "N8 · Pump data late", PumpAlert.Message(late.Value, Overlay.State.PumpDataApprox), ToolTipIcon.Warning);
        }
        private void ToggleVisibility()
        {
            if (Overlay.Visible) Overlay.Hide(); else { Overlay.Show(); Overlay.Render(); Overlay.KeepOnTop(); }
            UpdateMenus();
        }
        private void ToggleLock() { Config.Locked = !Config.Locked; Overlay.Apply(Config); SavePosition(); UpdateMenus(); }
        private void UpdateMenus()
        {
            lockMenu.Checked = Config.Locked;
            fitMenu.Enabled = !fitting; fitMenu.Text = fitting ? "Fitting estimate…" : LearnedEstimate.Current == null ? "Fit estimate to my data…" : "Refit estimate to my data…";
            unfitMenu.Enabled = !fitting && LearnedEstimate.Current != null;
            autoFitMenu.Checked = Config.AutoRefit;
            foreach (ToolStripMenuItem item in horizonMenu.DropDownItems) item.Checked = (int)item.Tag == Config.EstimateMinutes;
            foreach (var entry in pumpAlertMenu.DropDownItems) { var item = entry as ToolStripMenuItem; if (item != null && item.Tag is int) item.Checked = (int)item.Tag == Config.PumpAlertMinutes; }
            pumpAtNightMenu.Checked = Config.PumpAlertAtNight; pumpAtNightMenu.Enabled = Config.PumpAlertMinutes > 0;
            pumpAlertMenu.Enabled = Config.ShowsInsulinRow();
            lockMenu.Text = Config.Locked ? "Click-through locked    Ctrl+Alt+G" : "Move mode    Ctrl+Alt+G";
            visibility.Text = Overlay.Visible ? "Hide overlay    Ctrl+Alt+H" : "Show overlay    Ctrl+Alt+H";
        }
        public void OpenSettings()
        {
            if (settingsWindow == null || settingsWindow.IsDisposed) settingsWindow = new SettingsWindow(this);
            settingsWindow.Show(); settingsWindow.Activate();
        }
        private SetupWizard setupWizard;
        public void OpenSetup()
        {
            if (setupWizard == null || setupWizard.IsDisposed) setupWizard = new SetupWizard(this);
            setupWizard.Show(); setupWizard.Activate();
        }
        /// <summary>
        /// Saves what the setup wizard tested and shows its reading at once. The test read counts as this poll, so the next
        /// request waits for the usual interval; a Share session from the test is kept, so it does not sign in again.
        /// </summary>
        public void FinishSetup(Settings next, Reading reading, DexcomShareClient testedShare)
        {
            ApplySettings(next, false);
            if (testedShare != null && IsShare) { if (share != null) share.Dispose(); share = testedShare; }
            else if (testedShare != null) testedShare.Dispose();
            var now = DateTimeOffset.UtcNow;
            policy.Begin(now, Config.PollSeconds); policy.Success();
            Overlay.State.Accept(reading, Source);
            history.Merge(reading.Recent, now);
            policy.Schedule(now, reading.Time, Config.PollSeconds);
            try { SaveRates(); } catch (Exception) { }
            Overlay.Render();
            if (settingsWindow != null && !settingsWindow.IsDisposed) settingsWindow.Close();
        }
        public static Icon MakeIcon()
        {
            using (var bitmap = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bitmap))
            using (var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                g.Clear(Color.FromArgb(16, 33, 44));
                using (var brush = new SolidBrush(Color.FromArgb(103, 232, 204))) g.FillRectangle(brush, 0, 28, 32, 4);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; g.DrawString("N8", font, Brushes.White, 5, 6);
                IntPtr handle = bitmap.GetHicon();
                try { using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone(); }
                finally { DestroyIcon(handle); }
            }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        protected override void ExitThreadCore()
        {
            if (exiting) return;
            exiting = true; generation++; timer.Stop(); timer.Dispose(); request.Cancel();
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            if (metrics != null) { metrics.Dispose(); metrics = null; }
            if (settingsWindow != null) settingsWindow.Dispose();
            if (setupWizard != null) setupWizard.Dispose();
            tray.Visible = false; tray.ContextMenuStrip.Dispose(); tray.Dispose();
            Overlay.Dispose(); TrayIcon.Dispose(); client.Dispose(); if (share != null) share.Dispose(); request.Dispose();
            base.ExitThreadCore();
        }
    }
}
