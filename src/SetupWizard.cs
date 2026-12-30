using System;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace N8
{
    /// <summary>
    /// First-run setup: where the readings are, the login, units, then one test read before anything is saved. A family can
    /// go from install to a working overlay without knowing what Nightscout headers or tokens are. Settings stays for changes later.
    /// </summary>
    public sealed class SetupWizard : Form
    {
        private readonly OverlayApp app;
        private readonly Panel[] pages = new Panel[4];
        private int page;
        private readonly RadioButton gluroo = new RadioButton(), nightscout = new RadioButton(), share = new RadioButton(), mgdl = new RadioButton(), mmol = new RadioButton();
        private readonly ComboBox region = new ComboBox();
        private readonly TextBox address = new TextBox(), secret = new TextBox();
        private readonly CheckBox isApiSecret = new CheckBox(), showSecret = new CheckBox(), importClarity = new CheckBox();
        private readonly Label addressLabel = new Label(), secretLabel = new Label(), loginHelp = new Label(), testResult = new Label(), feedback = new Label(), importNote = new Label();
        private readonly Button back = new Button(), next = new Button(), retest = new Button();
        private Settings pending;
        private Reading tested;
        private DexcomShareClient testedShare;
        private bool testing;
        private int attempt;

        public SetupWizard(OverlayApp application)
        {
            app = application;
            Text = "N8 Glucose Overlay · Setup";
            ClientSize = new Size(600, 520); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 10);
            BackColor = Color.FromArgb(246, 248, 251); StartPosition = FormStartPosition.CenterScreen; Icon = app.TrayIcon;
            var header = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.FromArgb(16, 28, 40) };
            header.Controls.Add(new Label { Text = "N8  /  SET UP", ForeColor = Color.White, Font = new Font("Segoe UI", 17, FontStyle.Bold), Location = new Point(22, 18), AutoSize = true });
            var footer = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = Color.White };
            feedback.SetBounds(20, 6, 330, 52); feedback.Font = new Font("Segoe UI", 9); feedback.ForeColor = Color.FromArgb(145, 62, 42); footer.Controls.Add(feedback);
            back.Text = "Back"; back.SetBounds(360, 14, 100, 34); back.Click += delegate { GoTo(page - 1); }; footer.Controls.Add(back);
            next.Text = "Next"; next.SetBounds(470, 14, 110, 34); next.BackColor = Color.FromArgb(24, 97, 90); next.ForeColor = Color.White; next.FlatStyle = FlatStyle.Flat;
            next.Click += async delegate { await NextAsync(); }; footer.Controls.Add(next);
            var body = new Panel { Dock = DockStyle.Fill };
            for (int i = 0; i < pages.Length; i++) { pages[i] = new Panel { Dock = DockStyle.Fill, Visible = false }; body.Controls.Add(pages[i]); }
            Controls.Add(body); Controls.Add(footer); Controls.Add(header);

            var p = pages[0];
            Title(p, "Where are the readings?");
            Note(p, "Pick where this person's CGM readings already go. N8 only reads them; it never changes anything there.", 58, 44);
            Choice(p, share, "Dexcom Share (most families)", "Just the Dexcom login. Glucose only; unofficial, so Dexcom may change it.", 108);
            region.DropDownStyle = ComboBoxStyle.DropDownList; region.Items.AddRange(new object[] { "United States", "Outside the US", "Japan" }); region.SelectedIndex = 0;
            region.SetBounds(46, 166, 220, 30); p.Controls.Add(region);
            Choice(p, gluroo, "Gluroo (advanced)", "Uses Gluroo's Nightscout connection. Also shows insulin on board.", 210);
            Choice(p, nightscout, "My own Nightscout site (advanced)", "Any Nightscout site (self-hosted or a hosting service). Also shows insulin on board.", 270);
            share.CheckedChanged += delegate { region.Enabled = share.Checked; };
            share.Checked = true; region.Enabled = true;
            Note(p, "Display only. Keep the CGM app, pump and their alarms for treatment decisions; N8 gives no alarms or dosing advice.", 340, 44);

            p = pages[1];
            Title(p, "Sign in");
            loginHelp.SetBounds(24, 58, 548, 64); loginHelp.ForeColor = Color.FromArgb(65, 85, 101); p.Controls.Add(loginHelp);
            addressLabel.SetBounds(24, 128, 548, 24); addressLabel.ForeColor = Color.FromArgb(65, 85, 101); p.Controls.Add(addressLabel);
            address.SetBounds(24, 154, 548, 28); p.Controls.Add(address);
            secretLabel.SetBounds(24, 196, 548, 24); secretLabel.ForeColor = Color.FromArgb(65, 85, 101); p.Controls.Add(secretLabel);
            secret.SetBounds(24, 222, 548, 28); secret.UseSystemPasswordChar = true; p.Controls.Add(secret);
            showSecret.Text = "Show"; showSecret.SetBounds(24, 256, 120, 28); showSecret.CheckedChanged += delegate { secret.UseSystemPasswordChar = !showSecret.Checked; }; p.Controls.Add(showSecret);
            isApiSecret.Text = "This is the site's API secret, not an access token"; isApiSecret.SetBounds(150, 256, 420, 28); p.Controls.Add(isApiSecret);
            Note(p, "Saved encrypted for your Windows user only. Never logged or sent anywhere but the source you picked.", 300, 44);

            p = pages[2];
            Title(p, "Units");
            Choice(p, mgdl, "mg/dL", "For example 120. Used in the US and some other countries.", 70);
            Choice(p, mmol, "mmol/L", "For example 6.7. Used in the UK, Canada, Australia and much of Europe.", 130);
            mgdl.Checked = !app.Config.Mmol; mmol.Checked = app.Config.Mmol;
            Note(p, "The overlay shows the reading, its trend and a short estimate of where it is heading. You can change units, size and position later in Settings.", 200, 64);

            p = pages[3];
            Title(p, "Test the connection");
            testResult.SetBounds(24, 62, 548, 200); testResult.Font = new Font("Segoe UI", 11); testResult.ForeColor = Color.FromArgb(22, 41, 55); p.Controls.Add(testResult);
            retest.Text = "Test again"; retest.SetBounds(24, 270, 140, 32); retest.Click += async delegate { await TestAsync(); }; p.Controls.Add(retest);
            importClarity.Text = "After Finish, import a Dexcom Clarity export (optional)"; importClarity.SetBounds(24, 306, 548, 28); p.Controls.Add(importClarity);
            importNote.Text = "Personalizes the estimate at once. In Clarity: Export, 30 or 90 days. Only times and glucose values are read. Without it, N8 personalizes itself after about two weeks.";
            importNote.SetBounds(24, 334, 548, 44); importNote.ForeColor = Color.FromArgb(65, 85, 101); p.Controls.Add(importNote);
            GoTo(0);
        }

        private bool IsShare { get { return share.Checked; } }

        private void GoTo(int index)
        {
            page = Math.Max(0, Math.Min(pages.Length - 1, index));
            for (int i = 0; i < pages.Length; i++) pages[i].Visible = i == page;
            back.Enabled = page > 0 && !testing;
            next.Text = page == pages.Length - 1 ? "Finish" : "Next";
            next.Enabled = !testing && (page < pages.Length - 1 || tested != null);
            feedback.Text = "";
            // Nightscout and Gluroo sites hold weeks of history, so only Share needs the import to fit at once.
            importClarity.Visible = importNote.Visible = IsShare;
            if (!IsShare) importClarity.Checked = false;
            if (page == 1) ShowLogin();
        }

        private void ShowLogin()
        {
            isApiSecret.Visible = nightscout.Checked;
            if (IsShare)
            {
                loginHelp.Text = "Use the Dexcom login of the account that shares the readings (the one with the sensor, or the parent who set it up), not a follower's. Share must be turned on in the Dexcom app with at least one follower.";
                addressLabel.Text = "Dexcom username, email or phone number"; secretLabel.Text = "Dexcom password";
            }
            else if (gluroo.Checked)
            {
                loginHelp.Text = "In Gluroo: Connections → DIY / Nightscout (Loop). It shows the URL and the API secret.";
                addressLabel.Text = "Gluroo Nightscout URL (https://your-id.ns.gluroo.com)"; secretLabel.Text = "API secret";
            }
            else
            {
                loginHelp.Text = "Your site's address, and a read-only access token from Admin Tools (a role of \"readable\" is enough). The site's API secret also works but can change data, so a token is safer.";
                addressLabel.Text = "Nightscout URL (https://yoursite.example.com)"; secretLabel.Text = "Read-only access token";
            }
        }

        private async Task NextAsync()
        {
            feedback.Text = "";
            try
            {
                if (page == 1) pending = Build();
                if (page == pages.Length - 1) { Finish(); return; }
                GoTo(page + 1);
                if (page == pages.Length - 1) await TestAsync();
            }
            catch (ArgumentException ex) { feedback.Text = ex.Message; }
        }

        /// <summary>The settings this setup would save; throws ArgumentException with a message for the person when something is missing.</summary>
        private Settings Build()
        {
            var s = app.Config.Copy();
            string credential;
            if (IsShare)
            {
                s.Server = Credentials.SharePrefix + Credentials.ShareRegions[region.SelectedIndex];
                credential = Credentials.ShareCredential(address.Text, secret.Text);
            }
            else
            {
                s.Server = Credentials.ValidateServer(address.Text);
                if (gluroo.Checked && !Credentials.IsGluroo(s.Server)) throw new ArgumentException("That is not a Gluroo address. Gluroo's looks like https://your-id.ns.gluroo.com; for another site, go back and pick \"My own Nightscout site\".");
                if (secret.Text.Trim().Length == 0) throw new ArgumentException(gluroo.Checked ? "Enter the API secret." : "Enter the access token.");
                credential = gluroo.Checked || isApiSecret.Checked ? Credentials.Header(secret.Text, false) : Credentials.AccessToken(secret.Text);
                if (nightscout.Checked && !Credentials.IsGluroo(s.Server) &&
                    MessageBox.Show(this, "N8 will send this credential to " + s.Server + ".\n\nOnly continue if this is your own Nightscout site.", "Confirm Nightscout site", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                    throw new ArgumentException("Check the address, then continue.");
            }
            s.ProtectedCredential = Credentials.Protect(credential);
            s.ShareAccountId = null;
            return s;
        }

        /// <summary>One read from the chosen source (Share: sign in, then read). Nothing is saved until Finish.</summary>
        private async Task TestAsync()
        {
            if (pending == null || testing) return;
            testing = true; tested = null; int mine = ++attempt;
            if (testedShare != null) { testedShare.Dispose(); testedShare = null; }
            pending.Mmol = mmol.Checked;
            testResult.Text = "Connecting to " + Credentials.SourceName(pending.Server) + "…"; GoTo(page);
            string credential = Credentials.Unprotect(pending.ProtectedCredential);
            string message;
            DexcomShareClient client = null;
            try
            {
                Reading reading;
                using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40)))
                {
                    if (Credentials.IsShare(pending.Server))
                    {
                        client = new DexcomShareClient(Credentials.ShareRegion(pending.Server), credential, null);
                        reading = await client.FetchAsync(cancel.Token);
                    }
                    else using (var http = new GlurooClient()) reading = await http.FetchAsync(pending.Server, credential, cancel.Token);
                }
                if (IsDisposed || mine != attempt) { if (client != null) client.Dispose(); return; }
                if (reading == null) message = "Connected, but there are no recent readings. Check that the sensor is running and sharing, then test again.";
                else
                {
                    tested = reading; testedShare = client; client = null;
                    if (testedShare != null) pending.ShareAccountId = testedShare.AccountId;
                    var age = DateTimeOffset.UtcNow - reading.Time;
                    message = "Connected to " + Credentials.SourceName(pending.Server) + ".\n\nNewest reading: " + reading.Value(pending.Mmol) + " " + (pending.Mmol ? "mmol/L" : "mg/dL") + " " + reading.Arrow +
                        ", " + OverlayWindow.Age(age) + (age > TimeSpan.FromMinutes(15) ? " (old: check the sensor and its phone)" : "") + ".\n\nCompare it with the CGM app. If it matches, press Finish.";
                }
            }
            catch (ShareException ex)
            {
                message = ex.Locked ? "Dexcom has paused sign-ins for this account after too many attempts. Wait a while before trying again." :
                    ex.Auth ? "Dexcom refused the sign-in. Check the username, password and region, and that this is the account that shares, not a follower's." :
                    "Dexcom Share answered with an error (" + (ex.Code ?? "HTTP " + ex.StatusCode) + "). Try again later.";
            }
            catch (ApiException ex)
            {
                message = ex.StatusCode == 401 || ex.StatusCode == 403 ? "The site refused the credential. Check it (and, for Nightscout, whether it is a token or the API secret)." :
                    ex.StatusCode == 404 || (ex.StatusCode >= 300 && ex.StatusCode < 400) ? "Nothing answered at that address. Check the URL." :
                    ex.StatusCode == 429 ? "The site's daily request limit is used up. Try again after 00:00 UTC." : "The site answered HTTP " + ex.StatusCode + ". Try again later.";
            }
            catch (OperationCanceledException) { message = "No answer in time. Check the internet connection and try again."; }
            catch (FormatException) { message = "Something answered, but not with CGM readings. Check the address."; }
            catch (Exception) { message = "Could not connect. Check the internet connection and the address."; }
            finally { if (client != null) client.Dispose(); }
            if (IsDisposed || mine != attempt) return;
            testing = false; testResult.Text = message; GoTo(page);
        }

        private void Finish()
        {
            if (tested == null || pending == null) return;
            try
            {
                pending.Mmol = mmol.Checked;
                app.FinishSetup(pending, tested, testedShare);
                testedShare = null;
                bool import = importClarity.Checked;
                Close();
                if (import) { var _ = app.ImportClarityAsync(); }
            }
            catch (ArgumentException ex) { feedback.Text = ex.Message; }
            catch (Exception) { feedback.Text = "Could not save settings. Check access to your local app data folder."; }
        }

        /// <summary>For --ui-preview only: shows a page with a chosen source and a sample test result, without any request.</summary>
        internal void PreviewPage(int index, bool useShare, string result)
        {
            share.Checked = useShare; gluroo.Checked = !useShare;
            if (result != null) { testResult.Text = result; tested = new Reading(); }
            GoTo(index);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && testedShare != null) { testedShare.Dispose(); testedShare = null; }
            base.Dispose(disposing);
        }

        private static void Title(Control parent, string text) { parent.Controls.Add(new Label { Text = text, Location = new Point(22, 16), AutoSize = true, Font = new Font("Segoe UI", 15, FontStyle.Bold), ForeColor = Color.FromArgb(22, 41, 55) }); }
        private static void Note(Control parent, string text, int top, int height) { parent.Controls.Add(new Label { Text = text, Location = new Point(24, top), Size = new Size(548, height), ForeColor = Color.FromArgb(65, 85, 101) }); }
        private static void Choice(Control parent, RadioButton button, string title, string detail, int top)
        {
            button.Text = title; button.Font = new Font("Segoe UI", 10, FontStyle.Bold); button.SetBounds(24, top, 548, 26); parent.Controls.Add(button);
            parent.Controls.Add(new Label { Text = detail, Location = new Point(46, top + 26), Size = new Size(526, 30), ForeColor = Color.FromArgb(65, 85, 101), Font = new Font("Segoe UI", 9) });
        }
    }
}
