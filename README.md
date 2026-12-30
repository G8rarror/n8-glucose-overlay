# N8 Glucose Overlay

A small native Windows 11 application displaying glucose readings from [Gluroo](https://gluroo.com), any [Nightscout](https://nightscout.github.io) site, or Dexcom Share over your desktop and borderless-windowed games. It includes a transparent, always-on-top, click-through overlay, tray controls, trend arrows, change per 5 minutes, a 20-minute estimate that can be fitted to the person's own readings, insulin on board (IOB), local measurement timestamps, continuously updated reading age, and visible stale/offline states.

[Download the latest Windows release](https://github.com/G8rarror/n8-glucose-overlay/releases/latest)

![N8 Glucose Overlay displaying simulated data](docs/overlay-demo.png)

> **Secondary display only.** N8 shows data that may be minutes (glucose) or about an hour (pump data) old. It has no alarms and gives no treatment advice. Use the CGM, pump, or meter for every medical decision. N8 is an independent project, not affiliated with Gluroo, Nightscout, Dexcom, or Tandem.

## What you need

- A Windows 11 PC (Windows 10 with .NET Framework 4.8 should also work but is untested). Nothing else to install.
- One of these, receiving CGM readings (for example from a Dexcom G7):
  - **Dexcom Share**, the simplest for most families: the Dexcom app's **Share** turned on with at least one follower, and the **login of the account that shares** (the Dexcom account on the phone wearing the sensor, not a follower's). No other account is needed. See [Dexcom Share](#dexcom-share), or
  - advanced, adding insulin on board: a [Gluroo](https://gluroo.com) account with **Gluroo Global Connect / Nightscout** access turned on, or a [Nightscout](https://nightscout.github.io) site (self-run or hosted) on HTTPS. A **read-only access token** is the safest credential to give N8: in Nightscout, open **Admin Tools**, add a subject with the **readable** role, and copy its token.
- Optional, for the IOB row (Gluroo and Nightscout only): pump or loop data on the site. Gluroo, Loop, AndroidAPS, Trio and OpenAPS insulin on board are all read. For Tandem pumps see [docs/PUMP_DATA.md](docs/PUMP_DATA.md).

## Quick start

1. Download the **N8-Glucose-Overlay** ZIP from [Releases](https://github.com/G8rarror/n8-glucose-overlay/releases/latest) and extract it (right-click → **Extract All**).
2. Double-click **N8GlucoseOverlay.exe**. If Windows shows **"Windows protected your PC"**, click **More info → Run anyway** (see [Windows warning](#windows-warning)).
3. On first start the **setup wizard** opens: pick the source (Dexcom Share and its region, the default; or, advanced, Gluroo or your own Nightscout), sign in, pick mg/dL or mmol/L, and click **Test**. **Finish** is enabled once one test read succeeds. For Gluroo you need the Nightscout URL and **API Secret Token**; for Nightscout, the site's address and a read-only access token (details below). The wizard is also in the tray menu (**Setup wizard…**); everything it sets is in Settings too.
4. Drag the overlay where you want it (`Ctrl+Alt+G` toggles move mode; drag the bottom-right corner to resize), then lock it. Run **Install.cmd** if you want a Start menu entry.
5. Optional: the estimate fits itself to the person's own readings once two weeks are available (see [Reading states](#reading-states)). With Dexcom Share, tick **Import a Dexcom Clarity export** on the wizard's last page (or use **Import Dexcom Clarity export…** in the tray menu) to fit straight away instead of waiting.

## Run

1. Extract the **N8-Glucose-Overlay** ZIP to a folder you can write to.
2. Double-click **N8GlucoseOverlay.exe**. No administrator rights are needed.
3. **Gluroo:** open **Connections → DIY / Nightscout (Loop)** and generate or copy your Nightscout URL and credential. Some versions place this under Settings → Gluroo Global Connect Nightscout. **Nightscout:** use your site's address and an access token from **Admin Tools** (readable role), or the site's `API_SECRET`.
4. Paste the base URL, such as `https://your-id.ns.gluroo.com` or `https://yoursite.example.com`, into Settings. A different port or a path prefix (`https://example.com:8443/cgm`) works; plain `http://`, API paths and `?token=` in the address are refused. Then pick the credential format: **API secret (plain)**, **API secret header (40-character SHA-1)**, or **Read-only access token (Nightscout)**. For an address that is not Gluroo's, N8 asks you to confirm the site before it sends the credential.
5. Select **Save & connect**. The first request starts within a second when permitted by the request cooldown. If the site has readings, the overlay displays the latest one. If it is empty, confirm readings are reaching the site.

The Windows 11 built-in .NET Framework 4.8/4.8.1 is used. No SDK, Node, Python, WebView, account registration, or separate hosting is required to run the release.

### Windows warning

The executable is not code-signed, so Windows SmartScreen may say **"Windows protected your PC"** the first time. Click **More info**, check the app name is `N8GlucoseOverlay.exe`, and click **Run anyway**. If you prefer, compare the ZIP against the `.sha256` file on the release page (`Get-FileHash .\N8-Glucose-Overlay-<version>.zip`), or review the source and [build it yourself](#build-from-source).

To try the layout without credentials, check **Offline demo** in Settings, or run:

```powershell
.\N8GlucoseOverlay.exe --demo
```

Demo readings are labeled **DEMO / SIMULATED** and make no network requests. Demo mode lasts only for the current session. To connect to Gluroo, uncheck demo and save your connection.

## Install (optional)

Portable mode works directly from the extracted folder. To add a Start menu entry, double-click **Install.cmd**. It copies the application into `%LOCALAPPDATA%\Programs\N8 Glucose Overlay`; it does not require elevation and does not start the app automatically.

For optional sign-in startup and a desktop shortcut, open PowerShell in the extracted release folder and run:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -StartWithWindows -DesktopShortcut
```

Then open **N8 Glucose Overlay** from Start. To update, exit the app from the tray, extract the new release, and run its installer. Existing settings are kept. To disable sign-in startup, remove **N8 Glucose Overlay** from the Startup folder (`Win+R` → `shell:startup`).

## Controls

| Action | Control |
| --- | --- |
| Open settings | Double-click tray icon, or right-click → Settings |
| Lock / move | `Ctrl+Alt+G`, or tray → click-through locked / move mode |
| Reposition | Switch to move mode and drag the panel, then lock it |
| Resize | In move mode, drag the grip in the bottom-right corner (or Settings → Overlay → Size %, 75–200) |
| Hide / show | `Ctrl+Alt+H`, or tray menu |
| Recover position | Tray → Move to primary display |
| Choose a monitor | Settings → Overlay → display preset → Top right |
| Exact position | Settings → Overlay → X/Y in virtual desktop pixels; negative coordinates supported |
| Refresh | Tray → Refresh when allowed; cooldowns still apply |
| Pump data late notice | Tray → Pump data late notice: Off, after 90 minutes, 2 hours or 3 hours; Also overnight (see [Insulin on board](#insulin-on-board)) |
| Exit | Tray → Exit |

Look under the tray's hidden-icons chevron if you do not see N8. Settings includes size (75–200%), panel opacity (0–95%), mg/dL or mmol/L, stale threshold (5–30 minutes), and polling interval (120–900 seconds). Opacity **0%** leaves only the text visible. Position and display choices persist. Disconnected or invalid monitor positions are moved back onto a connected display. Windows DPI changes are handled as the overlay moves between displays. Shortcuts may be unavailable in restricted desktop sessions or if another app has registered them; use the tray controls in that case.

## Reading states

- **CURRENT** means the measurement is newer than your configured stale threshold; it does not guarantee real-time delivery. The reading's local date/time and age are displayed below it.
- **STALE** appears when the measurement reaches that threshold. The last known value remains visible with an amber treatment.
- **OFFLINE** indicates a failed connection while a retained reading may still be recent. Once old enough, **STALE** takes priority and the connection error remains on the status line.
- **WAITING** means no reading is available. Unknown trends display `?`, rather than assuming a flat trend.
- Failed requests and empty results keep the last reading and its original timestamp. Older results cannot replace a newer reading. Future timestamps more than two minutes ahead are rejected; smaller discrepancies say **Clock ahead**.
- **Delta** (for example `+6 / 5m`) is the change since the previous CGM reading, normalized to five minutes. It is hidden when there is no previous reading within ten minutes.
- **est. ~178 (150–205) in 20m** is a 20-minute estimate (the middle number) with a range the later reading should fall inside about 80% of the time. Out of the box it comes from the **damped trend**: a small Kalman filter tracks the level and rate of change through the last 30 minutes, and its projection lets the rate fade. Uneven readings widen the range, up to a cap. It only knows past CGM values, not insulin, food, or exercise, so it cannot anticipate a turn. It is hidden when there are fewer than three contiguous readings, a gap over 7.5 minutes, or a stale reading; when readings are chaotic it shows `est. — noisy readings` instead. Values outside the CGM range display as `<40` / `>400`.
- **Estimate shown** (Settings → Overlay, or the tray's *Estimate shown* menu) picks 5, 10, 15 or 20 minutes ahead; the default is 20. Shorter estimates miss by less but give less warning. The label shows the choice (`in 10m`). Low and high notices on the status line do not change with this setting.
- **est. paused · …** (from 1.6.0) replaces the estimate while the newest reading looks unreliable: above 400 or below 40 (`above/below sensor range`), a jump of 40 mg/dL or more between readings up to 7.5 minutes apart within the last 30 minutes (`sudden +58 step`, typical of a calibration or a sensor glitch), or the first 30 minutes after a gap of 25 minutes or more (`readings resumed after 40m gap`). The glucose value itself, the low and high notices and the official alarms are unaffected. On 90 days of the developer's data 1.6% of moments were flagged, and the estimate missed by 41 mg/dL on average at those moments against 17 elsewhere, so pausing it there removes the least trustworthy numbers. Pressure ("compression") lows were tested too but not flagged: their pattern matched real treated lows too often.
- **Fit estimate to my data…** (tray menu) fits the estimate to the person's own last 30 days. It uses the readings saved on the PC (see [Saved readings](#saved-readings)), plus, for Gluroo or Nightscout, the site's history downloaded in one read-only request; it fits on the PC (nothing is uploaded) and tests itself honestly first: the 30 days are split into four weeks, and each week is scored by a version fitted on the other three. It is only offered when it beats the damped trend overall and in at least three of the four weeks, and passes sanity checks; the dialog shows the scores so you can decide. On the developer's data it missed by 16.6 mg/dL on average, against 18.4 for the damped trend and 18.8 for assuming no change. It uses the filtered rate, the last step, the curve of the last 30 minutes and the current level, and deliberately has no "lows bounce back" term, because that bounce is someone treating the low. Near a low (the reading or the damped projection at 100 mg/dL or below, or a projected low at 20 minutes) the damped trend's estimate is shown instead, so the number never reads calmer than the low notice; in the 30- and 90-day evaluations this cut the lows the estimate missed by about 40%, for about 0.3 mg/dL more average miss. From 1.5.0 the fit also makes 5-, 10- and 15-minute estimates, each kept only if it beats the damped trend at its own horizon. Only the fitted numbers are saved, in `%LOCALAPPDATA%\N8GlucoseOverlay\fitted-model.json`. **Stop using fitted estimate** goes back to the damped trend. It needs at least 14 days of mostly unbroken readings.
- **Refit estimate automatically** (tray menu; on for new installs from 1.7.0) does the same fit without asking: daily until there is a first fit (so it lands as soon as 14 days are saved), then weekly. It switches to the new fit only when it passes every check above and misses no more than the fit in use on the same 30 days; if the fit in use no longer beats the damped trend, it goes back to the damped trend. Otherwise nothing changes, so checking often costs nothing in stability. A tray message says when the estimate changed, and each check adds one line of scores (no readings) to `%LOCALAPPDATA%\N8GlucoseOverlay\auto-refit.log`. It never runs while the site is pausing requests. Low and high notices are unaffected.
- **Heading below 70 in ~15m · estimate** replaces the status line, in amber, when the damped-trend estimate reaches 70 mg/dL within 30 minutes while falling. **Low possible now · check finger stick** appears when the CGM is at or below 85 and falling, or at or below 70 and not rising, because in a fast fall the CGM can read well above the real level. **Above 250 likely in ~Xm** when the estimate reaches 250. In a 30-day backtest on the developer's data the low notice came 5 minutes or more before 21 of 22 lows, and none were missed. It averaged 3 notices a day, about 1.2 of them false alarms. The notices always use the damped trend, fitted or not, because it warns earlier. These are estimates, not alerts; CGM, app and pump alarms remain the safety net.
- `--backtest entries.json` replays saved CGM entries through the model and its variants offline and writes `backtest.txt` next to the file. `--fit entries.json` runs the same fit as the tray item, offline, and writes `fit-report.txt`. `--evaluate entries.json` scores no change, the damped trend, Nightscout's AR2 and the fitted estimate at 5, 10, 15 and 20 minutes on the same moments, fitting only on other blocks of the history, and writes `evaluation.txt` (average and 95th-percentile miss, bias, range coverage, misses in fast moves and near lows). `--dexcom-api-fit` runs the same fit on history from Dexcom's official API; see [Dexcom API history (advanced)](#dexcom-api-history-advanced).
- **Forecast accuracy…** in the tray menu shows how far the estimates have been off over the last 7 days, compared with the older straight-line projection, and how often the actual reading fell inside the range. Each new reading and the estimates made with it are appended to `%LOCALAPPDATA%\N8GlucoseOverlay\forecast-log.csv` (kept for 30 days, never uploaded). From 1.5.0 each row also records when this PC first received the reading, the 5/10/15-minute estimates, and the IOB and pump-data time known then, and **Forecast accuracy…** shows how late readings arrive.

Polls follow the CGM's 5-minute cycle: the next request is sent about 5 minutes 15 seconds after the newest reading, so a new reading usually appears within a minute. If it is late, the app retries every two minutes (or your polling setting, if longer); with no data or signal loss it checks every 5 minutes. About 300-400 glucose requests per day. Repeated network failures back off to fifteen minutes. Incorrect credentials suspend polling until you enter a changed credential or URL. For 401/403, verify the URL and credential pair or regenerate the connection in Gluroo. HTTP 429 suspends requests until 00:00 UTC the following day; the budget is shared with your other GGC clients. Closing settings, refreshing, and restarting do not bypass the saved cooldown. See [API_COMPATIBILITY.md](API_COMPATIBILITY.md) for the verified contract and testing boundary.

## Privacy and scope

The app sends read-only HTTPS requests directly to your Gluroo or Nightscout site, or to Dexcom Share. It stores only the SHA-1 API header, the access token, or the Dexcom Share login, encrypted with Windows DPAPI for the current user, in `%LOCALAPPDATA%\N8GlucoseOverlay\settings.json`. A plain API secret is not saved. An access token is sent in the `Authorization: Bearer` header, never in the URL, so it does not end up in server logs. The stored credential is usable as it is, so treat it as a password; a read-only access token limits the damage if it leaks. DPAPI protects stored credentials from other Windows users, not from malicious programs running as you. Redirects are never followed. The URL and appearance preferences are stored normally; request timestamps are in `request-limits.json`. The forecast log keeps readings and estimates locally for 30 days for the accuracy check, and `cgm-history.csv` keeps reading times and values for 90 days for the fit ([Saved readings](#saved-readings)). No telemetry and no request/response logs are created.

Use this as a **secondary display only**. It provides no alarms, treatment recommendations, or device control. Use your CGM, pump, or meter directly for medical decisions. Gluroo's GGC is an experimental service and may change or stop responding. N8 is an independent application and is not affiliated with Gluroo, Nightscout or Dexcom.

## Dexcom Share

For a family with no Nightscout, N8 can read the newest readings straight from Dexcom Share (Settings → Source, or the setup wizard). Pick the region of the Dexcom account: **United States**, **outside the US**, or **Japan**. Enter the username and password of the account that shares, that is, the Dexcom account signed in on the phone wearing the sensor, with Share on and at least one follower. A follower's login does not work.

- Share is the interface Dexcom's follow app uses. It is **not an official or documented API** (it is the one Nightscout's Share bridge, pydexcom and Home Assistant use) and Dexcom may change it at any time.
- Requests: on the first sign-in N8 looks up the account ID; it saves the ID, signs in by ID afterwards, keeps the session, and reads the newest readings once per poll. Nothing is written to Dexcom. The login is encrypted with DPAPI like other credentials and only sent in the request body, never in a URL.
- A refused sign-in waits 15, 30, then 60 minutes before trying again, and the fourth refusal in a row stops until you save the login again, so N8 never locks the account. If Dexcom says there were too many attempts, N8 stops at once. Dexcom sometimes refuses the username lookup for a valid login; signing in by the saved ID avoids most of that.
- Share has glucose only, so the insulin row is hidden. Readings arrive with the same delay as the Dexcom follow app.
- Share keeps only 24 hours, so N8 saves each reading it receives (see [Saved readings](#saved-readings)) and asks Share for enough readings to fill any gap after the PC was off, up to the full 24 hours. **Fit estimate to my data…** works once 14 days are saved, or at once after importing a Dexcom Clarity export.

## Saved readings

N8 keeps the glucose readings it receives, from any source, in `%LOCALAPPDATA%\N8GlucoseOverlay\cgm-history.csv`: one line per reading with only the UTC time and the mg/dL value, nothing else, for 90 days. This is what the fit uses, so a Dexcom Share family needs no Nightscout or Gluroo site to get a fitted estimate. With Gluroo or Nightscout the site's history is still downloaded at fit time and merged in.

**Import Dexcom Clarity export…** (tray menu, or the wizard's last page) reads a CSV from [Dexcom Clarity](https://clarity.dexcom.com) (**Export**, 30 or 90 days) so the fit can run at once. Only the timestamp, event type and glucose value columns are read, and only sensor readings (EGV); the patient name, date of birth, device and transmitter rows are skipped and never stored. Calibrations and High/Low readings are skipped. Clarity times are local clock times; they are converted with the PC's time zone, including daylight saving changes, and if they line up with already-saved readings only after a whole-hour shift (an export from a phone in another time zone), that shift is applied. The file itself is not copied or kept. Deleting `cgm-history.csv` (or the whole folder, see [Uninstall](#uninstall)) removes the saved readings.

## Dexcom API history (advanced)

`--dexcom-api-fit` fits the estimate on history from Dexcom's **official** API v3, for Dexcom Share users who want a fitted estimate. The API is delayed (about 1 hour in the US, 3 hours elsewhere), so it is used for history only, never live. It needs a free developer app: register at [developer.dexcom.com](https://developer.dexcom.com) (the Limited access tier allows up to 5 users, enough for one family), add the redirect URI `http://127.0.0.1:53682/callback`, and note the client ID and secret. Then, with the overlay exited:

```powershell
$env:N8_DEXCOM_CLIENT_SECRET = '<client secret>'
.\N8GlucoseOverlay.exe --dexcom-api-fit --client-id <client id> --region us --days 30 --output .
```

It opens Dexcom's sign-in page, receives the one-time code on this PC only (the answer must carry the random `state` it sent), downloads the readings in windows of up to 30 days, runs the same fit and checks as **Fit estimate to my data…**, and writes `dexcom-api-fit.txt`. It applies nothing, and it never saves the client secret or any Dexcom token. Regions are `us`, `eu` (rest of the world), `jp` and `sandbox` (Dexcom's test data). This is a scaffold: it is covered by mocked tests but has not yet been run against a real Dexcom developer account.

This is a desktop composited overlay. Exclusive-fullscreen games, secure desktop/UAC prompts, and games that restrict overlays can cover it. Use borderless-windowed mode. It does not inject into games or interact with anti-cheat systems. Specific game compatibility and mixed-DPI hardware have not been manually tested.

## Treatments check (optional, read-only)

Run this to find out whether pump data (boluses, Control-IQ basal changes) reaches Gluroo without anyone entering it by hand, and how far behind it runs. Exit the overlay from the tray first, then run:

```powershell
.\N8GlucoseOverlay.exe --treatments-check
```

It uses your saved connection, sends one GET request to Gluroo's documented treatments endpoint, and respects the overlay's two-minute interval and daily limit. It opens a report window and saves the report as `treatments-check.txt` in `%LOCALAPPDATA%\N8GlucoseOverlay`. The report lists record types, counts, record ages and signs of automatic delivery. It never shows dose or carb amounts or notes. Run it a few times on different days to see the typical delay. The overlay itself reads at most five treatment records, only for the pump-data age (see Insulin on board). `--preview` writes `treatments-check-sample.txt` and `.png`, built from mocked data, so you can see the format first.

## Insulin on board

The IOB row shows the site's own insulin-on-board figure from `GET /api/v1/devicestatus.json?count=1`: Gluroo's `glurooIob`, Loop's `loop.iob.iob`, or AndroidAPS/Trio/OpenAPS `openaps.iob.iob`. It is fetched with a glucose poll at most every 10 minutes and hidden once 25 minutes old. With Gluroo it needs pump data in Gluroo; [docs/PUMP_DATA.md](docs/PUMP_DATA.md) explains how to get Tandem pump data there, either with Gluroo's built-in Tandem connection or with [tconnectsync](https://github.com/jwoglom/tconnectsync) and the helper scripts in [`tools/tconnectsync`](tools/tconnectsync). It is only as current as the pump data on the site: Tandem's phone app uploads about hourly, so recent boluses may be missing. `pump data Xm old` shows that age, in amber after 75 minutes. On the PC running tconnectsync it is read locally from `%LOCALAPPDATA%\tconnectsync\sync.log`. On other PCs it is estimated from the newest pump basal or bolus in `GET /api/v1/treatments.json?count=5` and marked `~`; it can read older than the truth, never newer. The pump screen is the authoritative IOB. To hide the row (for example with no pump data on the site), uncheck **Show insulin on board and pump-data age** in Settings → Overlay; N8 then makes no IOB or treatment requests, and IOB is also left out of the metrics and the forecast log. It is always hidden with Dexcom Share.

**Pump data late notice** (tray → **Pump data late notice**; from 1.8.0, on by default at 90 minutes). A tray message, not an alarm, shown once when no new pump data has arrived for that long, so the IOB may be missing recent doses. It asks you to check that the pump's phone app (for Tandem, the Mobi or t:slim app) is open and connected, and says nothing about dosing. Choices: **Off**, **After 90 minutes**, **After 2 hours**, **After 3 hours**. With the estimated (`~`) age it waits 30 minutes longer, because steady basal records can be 30 minutes apart. It is held overnight (22:00–07:00) unless **Also overnight** is ticked; if the data is still late at 07:00 it shows then. It shows again only after new pump data has arrived. It never shows when the pump-data time could not be read in the last 20 minutes or the site connection is failing, so a network problem never reads as a pump problem. It makes no extra requests and is unavailable when the IOB row is hidden. The thresholds come from 22 days of the developer's tconnectsync logs: the exact age passed 90 minutes about once every 4–5 days, each time a real stall (mostly overnight); the estimated age passed 120 minutes about as often, while at 90 minutes it would have fired about three times a day.

## Prometheus metrics (optional)

Settings → **Metrics** can serve the overlay's current values at `GET /metrics` for a Prometheus server on your network, so a Grafana dashboard can chart them. Series are `n8_glucose_mgdl`, `n8_glucose_delta_mgdl`, `n8_glucose_trend`, `n8_glucose_reading_age_seconds`, `n8_estimate_20m_mgdl` with `_low_` / `_high_`, `n8_estimate_mgdl`, `n8_estimate_low_mgdl` and `n8_estimate_high_mgdl` with a `minutes` label of 5, 10, 15 and 20, `n8_iob_units`, `n8_pump_data_age_seconds`, and `n8_stale`, `n8_offline`, `n8_low_notice` (0/1). Unknown values are left out; simulated demo readings are never exported. It reuses what the overlay already fetched, so it adds no requests to Nightscout, and no credential or site address appears in it.

It is off by default. When on, only the IP addresses you list get an answer; Windows Firewall must also let them in. Run as administrator:

```powershell
powershell -ExecutionPolicy Bypass -File .\Allow-Metrics.ps1 -AllowFrom 192.168.0.50   # -Remove to undo
```

This is health data: keep the Prometheus server and dashboard behind a login, and do not build alarms on these series. The CGM remains the alarm.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| No overlay visible | Look for the N8 icon under the tray's hidden-icons chevron. Use tray → **Move to primary display**, or `Ctrl+Alt+H` in case it is hidden. |
| **WAITING**, or "check the site URL" | Confirm readings appear in the Gluroo app or on the Nightscout site. Check the URL is the base address only (`https://your-id.ns.gluroo.com` or `https://yoursite.example.com`), with no API path or token. |
| "Authentication failed · update credentials" | The URL and credential must belong together, and the format must match: a plain API secret with **API secret (plain)**, the 40-character hex value with **SHA-1**, or a Nightscout access token with **Read-only access token**. A Nightscout token needs at least the **readable** role. |
| **STALE** | The site has no new reading. Check the phone running the CGM app has signal and is uploading. |
| **OFFLINE** | The PC cannot reach the site. It retries automatically, backing off up to 15 minutes. |
| "Daily API limit · paused until 00:00 UTC" | Gluroo's daily request limit (shared by every app using your Gluroo account) was reached. Fewer PCs or a longer polling interval helps. |
| "Not enough history" when fitting | The fit needs 14 days or more of mostly unbroken readings. Try again later. |
| "Did not beat the damped trend" when fitting | The fit was not reliably better on this person's data, so nothing changes. That is a valid result; try again after another few weeks. |
| IOB row missing | The site has no IOB yet (no pump or loop data), or IOB has not refreshed in 25 minutes. See [docs/PUMP_DATA.md](docs/PUMP_DATA.md). |
| IOB shows 0.00 after a bolus | Pump uploads are about hourly; wait for the next one. If it stays 0, set **Rapid Acting** insulin in Gluroo's insulin settings. |
| "pump data age unknown" or amber age | No pump record found, or none in 75 minutes. Check the phone's Tandem app is running, and run `upload-gaps.ps1` if you use tconnectsync. |
| "Dexcom sign-in refused · retry in Xm" | Check the username, password and region, and that it is the login of the account that shares, not a follower's. N8 retries after 15, 30 and 60 minutes, then stops; saving the login in Settings starts it again. |
| "Dexcom paused sign-ins" | Dexcom saw too many attempts. Wait (often about 10 minutes, sometimes longer), check the login in the Dexcom app, then save it in Settings. |
| Hidden behind a game | Switch the game to borderless-windowed. Exclusive fullscreen covers every overlay. |
| "Windows protected your PC" | See [Windows warning](#windows-warning). |

## Consoles, Mac, and phones

N8 is Windows-only. Xbox, PlayStation, and Switch do not allow third-party overlays over games. You can still see N8 while playing console games by streaming the console to a Windows PC (the Xbox app or PS Remote Play) in a window, which puts N8 on top as with any PC game.

For Android there is a companion home-screen widget, **N8 Glucose for Android**, showing the same glucose, trend, estimate range and IOB, from Gluroo, Nightscout or Dexcom Share; see [android/README.md](android/README.md). An iPhone version is not planned yet; on iPhone and watches, use the Gluroo and Dexcom apps directly.

## Contributing and feedback

Bug reports and ideas are welcome through [Issues](https://github.com/G8rarror/n8-glucose-overlay/issues). Please never post your site URL, API secret, access token, Tandem login, or screenshots showing them. Pull requests should keep the app read-only and pass `package.cmd`. Licensed under the [MIT License](LICENSE).

## Uninstall

Exit N8 from the tray, then run from its installed folder:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall.ps1
```

To also remove saved settings and credentials, append `-RemoveData`. Otherwise these are retained. For a portable copy, exit and delete the extracted folder; optionally delete `%LOCALAPPDATA%\N8GlucoseOverlay` to remove its saved configuration. Rotate credentials in Gluroo if you want to revoke API access.

## Build from source

From a Windows 11 checkout, run **build.cmd**. The compiler included with Windows .NET Framework builds `build\N8GlucoseOverlay.exe`; no package restore or third-party packages are required. `package.cmd` builds, verifies, and creates the release ZIP. These commands write only to the checkout's generated directories.

```powershell
.\build.cmd
# WinForms programs should be launched with -Wait when checking their exit code:
Start-Process .\build\N8GlucoseOverlay.exe -ArgumentList '--self-test --output artifacts' -Wait
Start-Process .\build\N8GlucoseOverlay.exe -ArgumentList '--smoke-test --output artifacts' -Wait
```

Self-tests use fake credentials, mocked HTTP responses, Windows encryption, and temporary profiles under the output folder. Smoke tests briefly show their own test windows and inspect native click-through, focus, topmost, and position behavior; they need an interactive Windows desktop. Neither contacts Gluroo. Reports are written to `artifacts\self-test.txt` and `artifacts\smoke-test.txt`. `--preview --output artifacts` renders the same overlay drawing code as PNGs for layout inspection, and `--ui-preview --output artifacts` renders the Settings window and each setup-wizard page. Tests do not read or modify your normal N8 profile.
