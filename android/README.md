# N8 Glucose for Android

A home-screen widget (plus a small silent notification) showing glucose from Gluroo, any Nightscout site, or Dexcom Share: trend arrow, change per 5 minutes, a 5- to 20-minute estimate range, a low/high notice and insulin on board (Gluroo and Nightscout only). It uses the same read-only requests, estimate, fit, sensor-quality checks and notices as the Windows overlay.

**Secondary display only.** It never alarms, never changes anything on the site, and never talks to the pump. Its only other notification is the optional "Pump data late" notice below. Keep relying on CGM, app and pump alarms.

## How it behaves

- **Fetches only while the screen is on**, and immediately when the screen turns on. When the screen is off nobody can see the widget, so it fetches no glucose and uses almost no battery (only the optional pump data check below runs, about every 30 minutes).
- One glucose request per CGM reading (about every 5 minutes, never closer than 2 minutes), plus the site's IOB at most every 10 minutes. After the screen was off, that same request asks for enough readings to fill the gap in the saved readings (up to 24 hours), so the history screens have no holes. Backs off on errors, stops on a rejected credential, and pauses until 00:00 UTC if Gluroo's daily limit is hit. Gluroo allows 5,000 requests per account per day; each phone or PC running N8 uses a few hundred.
- Android requires a visible notification for an app that keeps a widget this current. It is silent and low-priority, and doubles as a glance at the latest reading.
- **Pump data late notice** (Gluroo and Nightscout only; from 1.6.0, on by default). One ordinary notification, on its own "Pump data late" channel, when no new pump basal or bolus has reached the site for the chosen time plus 30 minutes: by default 90 + 30 = 120 minutes (choices: Off, 90 minutes, 2 hours, 3 hours). The phone only sees the newest pump record on the site (`GET /api/v1/treatments.json?count=5`), which can be 30 minutes old when the basal rate is steady, hence the extra 30; on 24 days of the developer's data, 120 minutes fired about once every 4–5 days, where 90 would have fired about three times a day. It asks you to check that the pump's phone app is open and connected, and says nothing about dosing. Held overnight (22:00–07:00) unless **Also overnight** is ticked; still late at 07:00, it shows then. Shown once per late spell, cleared when new pump data arrives, and never shown when the check itself failed. The check runs with the IOB (every 10 minutes while the screen is on) and, with the screen off, about every 30 minutes through Android's job scheduler: at most about 48 extra small requests a day. Turn the channel off in Android's notification settings, or choose Off, to stop it.
- The URL and credential stay on the phone. An API secret is turned into its SHA-1 header; an access token is kept as is and sent as a bearer token. Either is stored encrypted with a key held in the phone's keystore. Nothing is backed up or transferred to a new phone.

## Install

Android 8.0 or newer. The app is installed from an APK file, not the Play Store.

1. Copy `N8-Glucose-Android-1.7.0.apk` to the phone (USB cable, Google Drive, or email to yourself).
2. Open it on the phone. Android asks to allow installs from that source (Files, Drive, or Gmail); allow it for this install. Google Play Protect may warn that it does not recognise the app; choose **Install anyway**.
3. Open **N8 Glucose** and pick the **Source**. Most families use **Dexcom Share** (the default) and need no other account. For Gluroo or Nightscout (advanced; adds insulin on board), enter the site URL (Gluroo: `https://your-id.ns.gluroo.com`; Nightscout: your site address), choose the credential type (**API secret**, the 40-character **API secret header**, or a Nightscout **read-only access token** from Admin Tools, which is the safest choice), paste it, and tap **Save and start**. For an address that is not Gluroo's, the app asks you to confirm the site first. For **Dexcom Share** (from 1.4.0), pick the account's region and enter the username and password of the account that shares (the Dexcom account on the phone wearing the sensor, with Share on and at least one follower; a follower's login does not work). Either way it makes one test request and reports whether it was accepted. Allow notifications when asked.
4. Add the widget: long-press the home screen › **Widgets** › **N8 Glucose**, or tap **Add widget to home screen** in the app. It can be resized (see **Widget sizes and taps** below).
5. On phones that close background apps aggressively (Samsung, Xiaomi, OnePlus and others), tap **Battery settings for N8 Glucose** and set battery use to **Unrestricted**.

It restarts itself after a reboot. **Stop** pauses it; **Forget connection** removes the URL and token, the fit, the saved readings and the saved IOB from the phone. Uninstall like any app.

## App screens

From 1.7.0 the app is dark and has four tabs along the bottom. Before a connection is saved it opens on **Settings**.

- **Glucose**: the latest reading and a chart of the last 3, 6, 12 or 24 hours or 7 days, colored by range (under 70 coral, 70–180 teal, 180–250 amber, over 250 orange), with the current estimate as a dashed line. Drag across the chart to read any point. Below it, for the last 7, 14, 30 or 90 days of saved readings: time in range (70–180, with below 54 and above 250 shown separately), average, GMI (3.31 + 0.02392 × average), lows per week (under 70 for at least 15 minutes) and a daily pattern (median, 25–75% and 10–90% bands by half hour). It says how much of the period has readings. These describe the past only; they are not advice.
- **Insulin** (Gluroo and Nightscout only): the site's IOB now and a chart of the last 6, 12 or 24 hours or 3 days, plus when pump data last reached the site.
- **Estimate**: the current estimate, which model is in use (damped trend or fitted), and how far it missed at 5, 10, 15 and 20 minutes when replayed over the last 7 days of saved readings. If the fit used those days, the scores can read a little better than they will be.
- **Settings**: source, credential, estimate, fit, pump data notice, widget appearance and battery settings, as before.

**Saved IOB.** For the Insulin chart the app keeps the site's IOB, at most one value every 10 minutes while it is fetching, in its private storage (`iob-history.csv`: UTC time and units only) for 90 days. It is not backed up, and **Forget connection** deletes it. The chart starts empty and fills from the day 1.7.0 is installed.

## Widget sizes and taps

The widget has three looks by size: **small** (reading, arrow and age), **medium** (adds IOB, change, estimate and status) and **large** (adds a 3-hour chart with the estimate). Tapping the reading or chart opens the Glucose tab, the IOB opens Insulin, the change or estimate opens Estimate, and the age or status opens Settings.

**Widget appearance** (in Settings, or the widget's own settings when it is added or long-pressed on Android 12 and newer) sets background opacity, text size, and whether IOB, change, estimate and the chart are shown, with a live preview. Low and high notices always show.

**Fit estimate to my data** (in the app) fits the 20-minute estimate to the person's own last 30 days, exactly as the Windows overlay does. It uses the readings saved on the phone (below), plus, for Gluroo or Nightscout, one download of a few MB from the site (use Wi-Fi if data is limited); it is fitted on the phone and nothing is uploaded. It scores itself on weeks it was not fitted on and is only offered when it beats the built-in damped trend overall and in at least three of four weeks. Until then, and after **Stop using fitted estimate**, the damped trend is shown. **Refit automatically** (on by default from 1.5.0) checks daily until there is a first fit, then weekly, after a good reading; it switches only to a fit that passes every check and misses no more than the one in use, goes back to the damped trend if the fit in use stops beating it, and otherwise changes nothing. Low and high notices always use the damped trend. From 1.3.0 the fit also makes 5-, 10- and 15-minute estimates, each kept only if it beats the damped trend at its own horizon. Near a low (the reading or the damped projection at 100 mg/dL or below, or a projected low at 20 minutes) the damped trend's estimate is shown at every horizon, so the number never reads calmer than the low notice.

**Estimate** (in the app) picks how far ahead the widget and notification look: 5, 10, 15 or 20 minutes; the default is 20. Shorter estimates miss by less but give less warning. The label shows the choice (`in 10m`); low and high notices do not change with it.

**Dexcom Share** is the interface Dexcom's follow app uses; it is not an official or documented API and may change. The app looks up the account ID once, saves it, then signs in by ID and reuses the session. A refused sign-in waits 15, 30, then 60 minutes, and the fourth refusal in a row stops until the login is saved again, so the account is never locked; "too many attempts" from Dexcom stops at once. Share has glucose only (no IOB) and keeps 24 hours; after the phone was off or the screen dark for a while, the app asks for enough readings to fill the gap, up to the full 24 hours.

**Saved readings.** The app keeps the glucose readings it receives, from any source, in its private storage (`cgm-history.csv`): only the UTC time and mg/dL value of each reading, for 90 days. It is not backed up. This is what the fit uses, so a Dexcom Share family gets a fitted estimate after about two weeks without any Nightscout or Gluroo site. **Import Dexcom Clarity export** fits at once instead: export a CSV from [Dexcom Clarity](https://clarity.dexcom.com) (**Export**, 30 or 90 days) and pick it. Only the timestamp, event type and glucose value columns are read, and only sensor readings (EGV); the patient name, date of birth, device and transmitter rows are skipped and never stored, and the file is not copied. Clarity's local clock times are converted with the phone's time zone, including daylight saving; if they only line up with saved readings after a whole-hour shift (an export made in another time zone), that shift is applied.

## Widget states

| Shows | Meaning |
|---|---|
| `CURRENT` (teal) | Latest reading is under 10 minutes old. |
| `STALE` (amber) | Latest reading is 10 minutes old or more; estimate and change are hidden. |
| `OFFLINE` (red) | The last request failed; the line below says why. |
| `est. ~178 (150–205) in 20m` | Estimate at the chosen horizon (default 20 minutes) with a range that should hold the later reading about 80% of the time: the damped trend, or the fitted estimate once one is in use (same as the Windows overlay). `est. — noisy readings` when readings are chaotic. |
| `est. paused · sudden +58 step` | The newest reading looks unreliable, so the estimate is paused: above 400 or below 40, a jump of 40 or more between readings up to 7.5 minutes apart in the last 30 minutes, or the first 30 minutes after a gap of 25 minutes or more. The reading and notices are unaffected. |
| `Heading below 70 in ~15m · estimate` | Amber notice when the estimate reaches 70 within 30 minutes while falling. Not an alarm. |
| `Low possible now · check finger stick` | CGM at or below 85 and falling (or at or below 70 and not rising): in a fast fall the real level can be well below the CGM. |
| `IOB 1.35 u` | The site's insulin on board (Gluroo, Loop, AndroidAPS, Trio or OpenAPS), hidden once 25 minutes old. Only as current as the pump data on the site (Tandem uploads about hourly). |

## Build from source

Needs JDK 17 and the Android SDK (platform 35, build tools 35). From `android\`:

```bat
gradlew.bat testDebugUnitTest assembleRelease
```

Release signing reads a properties file named by `n8.signing=` in `local.properties` (`storeFile`, `storePassword`, `keyAlias`, `keyPassword`); without it the release APK is unsigned. Updates must be signed with the same key as the installed copy, or Android refuses them. The unit tests in `app/src/test` mirror the Windows overlay's forecast checks so both apps agree.
